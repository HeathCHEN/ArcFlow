# Isolated interactive UI regression for automatic preview password attempts,
# found-password labels, manual retry and inner/embedded manual unlock.
# Run only in a disposable interactive Windows VM profile with synthetic archives
# and synthetic password libraries (never real password files).
param(
    [string]$Artifacts = '',
    [string]$Engine = $env:ARCFLOW_TEST_7Z,
    [string]$OutDir = '',
    [switch]$IsolatedDesktop
)
$ErrorActionPreference = 'Stop'
if (!$IsolatedDesktop) { throw 'Use -IsolatedDesktop only in a disposable interactive Windows VM profile.' }
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
$types = [Windows.Automation.TreeScope]
$uia = [Windows.Automation.AutomationElement]
if (!$Artifacts) { $Artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts' }
$exe = Join-Path $Artifacts 'ArcFlow.Settings.exe'
$core = Join-Path $Artifacts 'ArcFlow.Core.dll'
$cli = Join-Path $Artifacts 'ArcFlow.exe'
foreach ($file in $exe, $core, $cli) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing artifact: $file" }
}
if ($Engine -and (Test-Path -LiteralPath $Engine -PathType Container)) { $Engine = Join-Path $Engine '7z.exe' }
if (!$Engine -or !(Test-Path -LiteralPath $Engine -PathType Leaf)) { throw 'Engine (7z.exe) is required.' }
$Engine = (Resolve-Path -LiteralPath $Engine).Path
$engineDir = (Get-Item -LiteralPath $Engine).DirectoryName
if (!(Test-Path -LiteralPath (Join-Path $engineDir '7z.dll') -PathType Leaf)) { throw '7z.dll missing beside engine.' }

$parent = [IO.Path]::GetTempPath().TrimEnd('\')
$id = [guid]::NewGuid().ToString('N')
if (!$OutDir) { $OutDir = Join-Path $parent "af-preview-password-ui-$id" }
$OutDir = [IO.Path]::GetFullPath($OutDir)
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$appDir = Join-Path $OutDir 'app'
$fixtureDir = Join-Path $OutDir 'fixtures'
foreach ($dir in $appDir, $fixtureDir, (Join-Path $OutDir 'target-out')) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
}
New-Item -ItemType Directory -Path $appDir, $fixtureDir -Force | Out-Null
Copy-Item -LiteralPath $exe, $core, $cli -Destination $appDir

$script:failed = 0
$script:preview = $null
$script:caseIndex = 0
$oldEnv = @{}
foreach ($key in 'LOCALAPPDATA', 'APPDATA', 'USERPROFILE', 'TEMP', 'TMP', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY', 'ARCFLOW_DISABLE_CLIPBOARD') {
    $oldEnv[$key] = [Environment]::GetEnvironmentVariable($key)
    $value = if ($key -eq 'ARCFLOW_DISABLE_LEGACY_DISCOVERY' -or $key -eq 'ARCFLOW_DISABLE_CLIPBOARD') { '1' } else {
        [IO.Directory]::CreateDirectory((Join-Path $OutDir $key)).FullName
    }
    [Environment]::SetEnvironmentVariable($key, $value)
}

function Report([string]$name, [bool]$ok, [string]$detail = '') {
    Write-Output ("CASE|$name|" + $(if ($ok) { 'PASS' } else { 'FAIL' }) + "|$detail")
    if (!$ok) { $script:failed++ }
}

function Write-Utf8([string]$path, [string]$text) {
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
}

function Run-7z([string[]]$Arguments) {
    $out = & $Engine @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw ("7z failed ($LASTEXITCODE): " + ($Arguments -join ' ') + "`n" + ($out -join "`n")) }
}

function New-Ini([string]$language, [string]$theme, [int]$autoProbe, [string]$extra, [string]$targetDir) {
    $script:caseIndex++
    $ini = Join-Path $appDir 'ArcFlow.ini'
    $lines = @(
        '[set]',
        "zipDir=$engineDir",
        "targetDir=$targetDir",
        'extractToSameNameFolder=0',
        'previewCache=0',
        "previewAutoProbe=$autoProbe",
        'embeddedAuto=1',
        'passProbeEnabled=1',
        'previewPageSize=100',
        'previewMaxNested=8',
        'nesting=1',
        'watchEnabled=0',
        'winrarFallback=0',
        'bsdtarFallback=0',
        'resultNotify=0',
        'openFolderAfter=0',
        'delSource=0',
        'delWhenHasPass=0',
        'delAfterCopy=0',
        "appearance=$theme",
        "language=$language",
        '[ext]', '1=zip', '2=rar', '3=7z', '4=001', '5=cab', '6=bz2', '7=gz', '8=gzip', '9=tar',
        '[extExp]', '1=^\d+$', '2=zi', '3=7', '4=z',
        '[temp]', 'lastPass='
    )
    $text = (($lines -join "`r`n") + "`r`n") + $extra
    Write-Utf8 $ini $text
    return $ini
}

function Stop-Preview {
    if ($script:preview) {
        try {
            if (!$script:preview.HasExited) {
                $script:preview.CloseMainWindow() | Out-Null
                if (!$script:preview.WaitForExit(3000)) { $script:preview.Kill() }
            }
        } catch { }
        $script:preview = $null
    }
    Start-Sleep -Milliseconds 250
}

function Start-Preview([string]$archive) {
    Stop-Preview
    $proc = Start-Process -FilePath (Join-Path $appDir 'ArcFlow.Settings.exe') -ArgumentList @('--preview', ('"' + $archive + '"')) -WorkingDirectory $appDir -PassThru
    $script:preview = $proc
    for ($i = 0; $i -lt 80; $i++) {
        Start-Sleep -Milliseconds 250
        $proc.Refresh()
        if ($proc.HasExited) { throw '预览窗口提前退出' }
        if ($proc.MainWindowHandle -ne 0) {
            Start-Sleep -Milliseconds 300
            return [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
        }
    }
    throw '未找到预览窗口'
}

function Find-TreeItem($win, [string]$name) {
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::TreeItem)),
        (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, $name)))
    return $win.FindFirst($types::Descendants, $cond)
}

function Find-Button($win, [string]$name) {
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Button)),
        (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, $name)))
    return $win.FindFirst($types::Descendants, $cond)
}

function Find-ById($win, [string]$id) {
    if (!$win) { return $null }
    try { return $win.FindFirst($types::Descendants, [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $id)) } catch { return $null }
}

function Button-Visible($win, [string]$name) {
    $b = Find-Button $win $name
    if (!$b) { return $false }
    try { return (-not [bool]$b.Current.IsOffscreen) } catch { return $false }
}

function Get-Texts($win) {
    $list = @()
    try {
        $all = $win.FindAll($types::Descendants, [Windows.Automation.Condition]::TrueCondition)
        foreach ($el in $all) {
            try { $name = $el.Current.Name; if ($name) { $list += [string]$name } } catch { }
            try {
                $pattern = $null
                if ($el.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
                    $value = $pattern.Current.Value
                    if ($value) { $list += [string]$value }
                }
            } catch { }
        }
    } catch { }
    return $list
}

function Wait-Condition([scriptblock]$test, [int]$seconds = 25) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $test) { return $true } } catch { }
        Start-Sleep -Milliseconds 200
    }
    try { return [bool](& $test) } catch { return $false }
}

function Get-PasswordStatus {
    $w = $script:previewWindow
    $e = Find-ById $w 'PreviewPasswordStatus'
    if ($e) { try { return [string]$e.Current.Name } catch { } }
    return ''
}

function Get-FoundPasswordElement {
    $w = $script:previewWindow
    $e = Find-ById $w 'PreviewFoundPassword'
    if (!$e) { return $null }
    try {
        if ([bool]$e.Current.IsOffscreen) { return $null }
        return $e
    } catch { return $null }
}

function Wait-FoundPassword([string]$password, [int]$seconds = 25) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        $e = Get-FoundPasswordElement
        if ($e) {
            try {
                $name = [string]$e.Current.Name
                if ($name.IndexOf($password, [StringComparison]::Ordinal) -ge 0) { return $e }
            } catch { }
        }
        Start-Sleep -Milliseconds 120
    }
    return $null
}

function Test-CopyFoundPassword([string]$password) {
    try { [System.Windows.Forms.Clipboard]::Clear() } catch { }
    $e = Wait-FoundPassword $password 15
    if (!$e) { return [pscustomobject]@{ Ok = $false; Name = ''; Clipboard = ''; CopiedName = '' } }
    $before = ''
    try { $before = [string]$e.Current.Name } catch { }
    try { $e.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { return [pscustomobject]@{ Ok = $false; Name = $before; Clipboard = ''; CopiedName = '' } }
    $clip = ''
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
        try { $clip = [string][System.Windows.Forms.Clipboard]::GetText() } catch { $clip = '' }
        if ($clip -eq $password) { break }
    }
    $after = ''
    $deadline = [DateTime]::UtcNow.AddSeconds(3)
    while ([DateTime]::UtcNow -lt $deadline) {
        $e2 = Get-FoundPasswordElement
        if ($e2) { try { $after = [string]$e2.Current.Name } catch { } }
        if ($after -match '已复制') { break }
        Start-Sleep -Milliseconds 60
    }
    $ok = ($clip -eq $password) -and ($before.IndexOf($password, [StringComparison]::Ordinal) -ge 0) -and ($after -match '已复制')
    return [pscustomobject]@{ Ok = $ok; Name = $before; Clipboard = $clip; CopiedName = $after }
}

function Save-Screenshot($win, [string]$name) {
    try {
        $rect = $win.Current.BoundingRectangle
        if ($rect.Width -le 0 -or $rect.Height -le 0) { return }
        $bmp = New-Object System.Drawing.Bitmap([int]$rect.Width, [int]$rect.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen([int]$rect.Left, [int]$rect.Top, 0, 0, $bmp.Size)
        $path = Join-Path $OutDir $name
        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose()
        $bmp.Dispose()
    } catch { }
}

function Get-ProcessWindows([int]$processId) {
    $out = @()
    try {
        $cond = [Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, $processId)
        $wins = $uia::RootElement.FindAll($types::Children, $cond)
        foreach ($w in $wins) {
            $out += $w
        }
    } catch { }
    return $out
}

function Find-PasswordDialog([int]$processId, [int]$seconds = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        $editCond = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)),
            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '密码')))
        $editCond2 = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)),
            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, 'Password')))
        if ($script:previewWindow) {
            try {
                $edit = $script:previewWindow.FindFirst($types::Descendants, $editCond)
                if (!$edit) { $edit = $script:previewWindow.FindFirst($types::Descendants, $editCond2) }
                if ($edit) {
                    $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
                    $cur = $edit
                    for ($k = 0; $k -lt 16 -and $cur; $k++) {
                        if ($cur.Current.ControlType -eq [Windows.Automation.ControlType]::Window) { return $cur }
                        $cur = $walker.GetParent($cur)
                    }
                    return $script:previewWindow
                }
            } catch { }
        }
        foreach ($w in @(Get-ProcessWindows $processId)) {
            try {
                if ($w.FindFirst($types::Descendants, $editCond)) { return $w }
                if ($w.FindFirst($types::Descendants, $editCond2)) { return $w }
            } catch { }
        }
        if ([DateTime]::UtcNow -ge $deadline) { break }
        Start-Sleep -Milliseconds 150
    } while ($true)
    return $null
}

function Submit-PasswordDialog($dialog, [string]$password) {
    $edit = $null
    $editCond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)),
        (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '密码')))
    $edit = $dialog.FindFirst($types::Descendants, $editCond)
    if (!$edit) {
        $editCond2 = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)),
            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, 'Password')))
        $edit = $dialog.FindFirst($types::Descendants, $editCond2)
    }
    if (!$edit) { throw '找不到密码输入框' }
    $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($password)
    Start-Sleep -Milliseconds 120
    $ok = $null
    foreach ($name in '确定', 'OK') {
        $okCond = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Button)),
            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, $name)))
        $ok = $dialog.FindFirst($types::Descendants, $okCond)
        if ($ok) { break }
    }
    if (!$ok) { throw '找不到密码确认按钮' }
    $ok.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Get-TextLike([string]$pattern) {
    $w = $script:previewWindow
    return @(Get-Texts $w | Where-Object { $_ -match $pattern })
}

try {
    # ---------- synthetic fixtures (all passwords synthetic) ----------
    $splitWork = Join-Path $fixtureDir 'split-src'
    New-Item -ItemType Directory -Path $splitWork -Force | Out-Null
    $rng = New-Object byte[] 14000
    $rand = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rand.GetBytes($rng)
    $rand.Dispose()
    [IO.File]::WriteAllBytes((Join-Path $splitWork 'big.bin'), $rng)
    Write-Utf8 (Join-Path $splitWork 'secret.txt') 'synthetic split secret'
    $splitHeader = Join-Path $fixtureDir 'split-header.7z'
    Write-Utf8 (Join-Path $splitWork 'deep-missing.txt') 'synthetic inner secret'
    Write-Utf8 (Join-Path $splitWork 'deep-embed.txt') 'synthetic embedded secret'
    $innerMissing = Join-Path $splitWork 'inner-missing.zip'
    $outerMissing = Join-Path $splitWork 'outer-missing.zip'
    $innerEmbed = Join-Path $splitWork 'inner-embed.zip'
    $outerEmbed = Join-Path $splitWork 'outer-embed.zip'
    Push-Location $splitWork
    try {
        Run-7z @('a', '-t7z', '-mhe=on', '-pUiSplitPass31', '-v4k', '-bsp0', '-bd', '-y', $splitHeader, 'big.bin', 'secret.txt')
        Run-7z @('a', '-tzip', '-mem=AES256', '-pUiMissingInner31', '-bsp0', '-bd', '-y', $innerMissing, 'deep-missing.txt')
        Run-7z @('a', '-tzip', '-mem=AES256', '-pUiOuterPass31', '-bsp0', '-bd', '-y', $outerMissing, $innerMissing)
        Run-7z @('a', '-tzip', '-mem=AES256', '-pUiEmbedded31', '-bsp0', '-bd', '-y', $innerEmbed, 'deep-embed.txt')
        $carrier = Join-Path $splitWork 'carrier.jpg'
        $prefix = New-Object byte[] 384
        for ($i = 0; $i -lt $prefix.Length; $i++) { $prefix[$i] = [byte](($i * 5 + 11) % 251) }
        $prefix[0] = 0xFF; $prefix[1] = 0xD8; $prefix[2] = 0xFF; $prefix[3] = 0xE0
        $fs = [IO.File]::Create($carrier)
        try {
            $fs.Write($prefix, 0, $prefix.Length)
            $zipBytes = [IO.File]::ReadAllBytes($innerEmbed)
            $fs.Write($zipBytes, 0, $zipBytes.Length)
        } finally { $fs.Dispose() }
        Run-7z @('a', '-tzip', '-bsp0', '-bd', '-y', $outerEmbed, $carrier)
    } finally { Pop-Location }
    $headerWork = Join-Path $fixtureDir 'header-src'
    New-Item -ItemType Directory -Path $headerWork -Force | Out-Null
    Write-Utf8 (Join-Path $headerWork 'a.txt') 'synthetic header secret'
    $secretHeader = Join-Path $fixtureDir 'secret-header.7z'
    Push-Location $headerWork
    try { Run-7z @('a', '-t7z', '-mhe=on', '-pArcFlowPass!', '-bsp0', '-bd', '-y', $secretHeader, 'a.txt') } finally { Pop-Location }
    $splitFirst = $splitHeader + '.001'
    if (!(Test-Path -LiteralPath ($splitHeader + '.002'))) { throw 'split header fixture did not produce multiple volumes' }
    $passFile = Join-Path $OutDir 'pass-plain.txt'
    Write-Utf8 $passFile ("WrongUiPass31`r`nUiSplitPass31`r`n")
    $outBase = Join-Path $OutDir 'target-out'
    New-Item -ItemType Directory -Path $outBase -Force | Out-Null

    # ---------- 1) Chinese light: split .7z.001 auto hit from external passFiles ----------
    $target1 = Join-Path $outBase 'case1'
    New-Item -ItemType Directory -Path $target1 -Force | Out-Null
    $null = New-Ini 'zh-CN' 'light' 0 ("[passFiles]`r`n1=$passFile`r`n") $target1
    $win = Start-Preview $splitFirst
    $script:previewWindow = $win
    try {
        $treeOk = Wait-Condition { (Find-TreeItem $win 'big.bin') -and (Find-TreeItem $win 'secret.txt') } 30
        $texts = (Get-Texts $win) -join "`n"
        $summaryOk = ($texts -match '2 个文件') -and ($texts -match '已加密')
        $sourceOk = $texts -match '密码来自密码库'
        $copy = Test-CopyFoundPassword 'UiSplitPass31'
        $noManual = (-not (Button-Visible $win '输入密码预览')) -and (-not (Button-Visible $win '输入密码'))
        Save-Screenshot $win 'zh-light-split-auto.png'
        Report 'ui_zh_light_split_auto_tree' ($treeOk -and $summaryOk) ("tree=$treeOk summary=$summaryOk")
        Report 'ui_zh_light_split_source_and_no_manual' ($sourceOk -and $noManual) ("source=$sourceOk noManual=$noManual")
        Report 'ui_zh_light_split_found_tag_copy' $copy.Ok ("name=$($copy.Name) copied=$($copy.CopiedName) clip=$($copy.Clipboard)")
    } catch { Report 'ui_zh_light_split_auto_tree' $false $_.Exception.Message } finally { Stop-Preview }

    # ---------- 2) Chinese dark: split .7z.001 auto hit ----------
    $target2 = Join-Path $outBase 'case2'
    New-Item -ItemType Directory -Path $target2 -Force | Out-Null
    $null = New-Ini 'zh-CN' 'dark' 0 ("[passFiles]`r`n1=$passFile`r`n") $target2
    $win = Start-Preview $splitFirst
    $script:previewWindow = $win
    try {
        $treeOk = Wait-Condition { (Find-TreeItem $win 'big.bin') -and (Find-TreeItem $win 'secret.txt') } 30
        $tag = Wait-FoundPassword 'UiSplitPass31' 15
        $sourceOk = ((Get-Texts $win) -join "`n") -match '密码来自密码库'
        Save-Screenshot $win 'zh-dark-split-auto.png'
        Report 'ui_zh_dark_split_auto' ($treeOk -and ($null -ne $tag) -and $sourceOk) ("tree=$treeOk tag=$($null -ne $tag) source=$sourceOk")
    } catch { Report 'ui_zh_dark_split_auto' $false $_.Exception.Message } finally { Stop-Preview }

    # ---------- 3) English light: split .7z.001 auto hit, no untranslated Chinese ----------
    $target3 = Join-Path $outBase 'case3'
    New-Item -ItemType Directory -Path $target3 -Force | Out-Null
    $null = New-Ini 'en' 'light' 0 ("[passFiles]`r`n1=$passFile`r`n") $target3
    $win = Start-Preview $splitFirst
    $script:previewWindow = $win
    try {
        $treeOk = Wait-Condition { (Find-TreeItem $win 'big.bin') -and (Find-TreeItem $win 'secret.txt') } 30
        $tag = Wait-FoundPassword 'UiSplitPass31' 15
        Start-Sleep -Milliseconds 500
        $texts = @(Get-Texts $win)
        $joined = $texts -join "`n"
        $enOk = ($joined -match '2 file\(s\)') -and ($joined -match 'Encrypted') -and ($joined -match 'Password from password library')
        $cjk = @($texts | Where-Object { $_ -match '[\u4e00-\u9fff]' })
        Save-Screenshot $win 'en-light-split-auto.png'
        Report 'ui_en_light_split_auto' ($treeOk -and ($null -ne $tag) -and $enOk) ("tree=$treeOk tag=$($null -ne $tag) en=$enOk")
        Report 'ui_en_light_no_chinese' ($cjk.Count -eq 0) ("cjk=" + ($cjk -join ' | '))
    } catch { Report 'ui_en_light_split_auto' $false $_.Exception.Message } finally { Stop-Preview }

    # ---------- 4) Chinese light: all candidates miss -> manual retry, wrong password then success ----------
    $target4 = Join-Path $outBase 'case4'
    New-Item -ItemType Directory -Path $target4 -Force | Out-Null
    $null = New-Ini 'zh-CN' 'light' 0 ("[password]`r`n1=WrongUiA31`r`n2=WrongUiB31`r`n") $target4
    $win = Start-Preview $secretHeader
    $script:previewWindow = $win
    try {
        $lockedOk = Wait-Condition {
            (Find-ById $win 'PreviewPasswordStatus') -and
            ((Get-PasswordStatus) -match '密码库未命中（已试 2 条）') -and
            (Button-Visible $win '输入密码预览')
        } 30
        $treeTexts = (Get-Texts $win) -join "`n"
        $placeholderOk = $treeTexts -match '需要密码才能查看目录'
        $lockedCond = New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '需要密码才能查看目录')
        $placeholderEl = $win.FindFirst($types::Descendants, $lockedCond)
        $noDialog = $null -eq (Find-PasswordDialog $script:preview.Id 0)
        Save-Screenshot $win 'zh-light-miss-locked.png'
        Report 'ui_zh_light_miss_stops_locked' ($lockedOk -and $placeholderOk -and ($null -ne $placeholderEl) -and $noDialog) ("locked=$lockedOk placeholder=$placeholderOk noDialog=$noDialog")
        $btn = Find-Button $win '输入密码预览'
        $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog = Find-PasswordDialog $script:preview.Id 12
        if (!$dialog) { throw '未弹出密码输入框' }
        Submit-PasswordDialog $dialog 'WrongUiManual31'
        $wrongOk = Wait-Condition { (Get-PasswordStatus) -match '密码不正确，请重试' } 20
        $stillLocked = ((Get-Texts $win) -join "`n") -match '需要密码才能查看目录'
        Save-Screenshot $win 'zh-light-miss-wrong.png'
        Report 'ui_zh_light_wrong_password_hint' ($wrongOk -and $stillLocked) ("wrong=$wrongOk stillLocked=$stillLocked")
        $btn2 = Find-Button $win '输入密码预览'
        if (!$btn2) { $btn2 = Find-Button $win '输入密码' }
        $btn2.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog2 = Find-PasswordDialog $script:preview.Id 12
        if (!$dialog2) { throw '第二次未弹出密码输入框' }
        Submit-PasswordDialog $dialog2 'ArcFlowPass!'
        $manualOk = Wait-Condition { (Find-TreeItem $win 'a.txt') -or (Find-TreeItem $win 'a_1.txt') } 30
        $tag = Wait-FoundPassword 'ArcFlowPass!' 15
        $srcTexts = @(Get-TextLike '密码由你输入')
        $copy = Test-CopyFoundPassword 'ArcFlowPass!'
        Save-Screenshot $win 'zh-light-miss-manual-done.png'
        Report 'ui_zh_light_manual_retry_loads_tree' ($manualOk -and ($null -ne $tag) -and ($srcTexts.Count -gt 0)) ("tree=$manualOk tag=$($null -ne $tag) source=$($srcTexts.Count)")
        Report 'ui_zh_light_manual_found_tag_copy' $copy.Ok ("name=$($copy.Name) clip=$($copy.Clipboard)")
    } catch { Report 'ui_zh_light_miss_stops_locked' $false $_.Exception.Message } finally { Stop-Preview }

    # ---------- 5) Chinese light: inner encrypted archive miss -> manual prompt -> retry ----------
    $target5 = Join-Path $outBase 'case5'
    New-Item -ItemType Directory -Path $target5 -Force | Out-Null
    $null = New-Ini 'zh-CN' 'light' 1 ("[password]`r`n1=WrongUiA31`r`n2=UiOuterPass31`r`n") $target5
    $win = Start-Preview $outerMissing
    $script:previewWindow = $win
    try {
        $missOk = Wait-Condition {
            (Find-TreeItem $win 'inner-missing.zip') -and
            ((Get-PasswordStatus) -match '部分内层或内藏压缩包已加密') -and
            (Button-Visible $win '输入密码')
        } 35
        $noOuterButton = -not (Button-Visible $win '输入密码预览')
        Save-Screenshot $win 'zh-light-inner-miss.png'
        Report 'ui_zh_light_inner_miss_notice' ($missOk -and $noOuterButton) ("miss=$missOk noOuter=$noOuterButton status=$(Get-PasswordStatus)")
        $btn = Find-Button $win '输入密码'
        $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog = Find-PasswordDialog $script:preview.Id 12
        if (!$dialog) { throw '内层未弹出密码输入框' }
        Submit-PasswordDialog $dialog 'WrongInnerUi31'
        $wrongOk = Wait-Condition { (Get-PasswordStatus) -match '密码不正确，请重试' } 20
        Report 'ui_zh_light_inner_wrong_hint' $wrongOk ("status=$(Get-PasswordStatus)")
        $btn2 = Find-Button $win '输入密码'
        $btn2.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog2 = Find-PasswordDialog $script:preview.Id 12
        if (!$dialog2) { throw '内层第二次未弹出密码输入框' }
        Submit-PasswordDialog $dialog2 'UiMissingInner31'
        $childOk = Wait-Condition { [bool](Find-TreeItem $win 'deep-missing.txt') } 35
        $tag = Wait-FoundPassword 'UiMissingInner31' 15
        $copy = Test-CopyFoundPassword 'UiMissingInner31'
        Save-Screenshot $win 'zh-light-inner-done.png'
        Report 'ui_zh_light_inner_manual_unlock' ($childOk -and ($null -ne $tag)) ("child=$childOk tag=$($null -ne $tag)")
        Report 'ui_zh_light_inner_found_tag_copy' $copy.Ok ("name=$($copy.Name) clip=$($copy.Clipboard)")
    } catch { Report 'ui_zh_light_inner_miss_notice' $false $_.Exception.Message } finally { Stop-Preview }

    # ---------- 6) Chinese light: embedded archive miss -> manual prompt -> unlock ----------
    $target6 = Join-Path $outBase 'case6'
    New-Item -ItemType Directory -Path $target6 -Force | Out-Null
    $null = New-Ini 'zh-CN' 'light' 1 ("[password]`r`n1=WrongUiA31`r`n2=WrongUiB31`r`n") $target6
    $win = Start-Preview $outerEmbed
    $script:previewWindow = $win
    try {
        $missOk = Wait-Condition {
            (Find-TreeItem $win 'carrier.jpg') -and
            ((Get-PasswordStatus) -match '部分内层或内藏压缩包已加密') -and
            (Button-Visible $win '输入密码')
        } 35
        Save-Screenshot $win 'zh-light-embedded-miss.png'
        Report 'ui_zh_light_embedded_miss_notice' $missOk ("miss=$missOk status=$(Get-PasswordStatus)")
        $btn = Find-Button $win '输入密码'
        $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $dialog = Find-PasswordDialog $script:preview.Id 12
        if (!$dialog) { throw '内藏未弹出密码输入框' }
        Submit-PasswordDialog $dialog 'UiEmbedded31'
        $childOk = Wait-Condition { [bool](Find-TreeItem $win 'deep-embed.txt') } 40
        $tag = Wait-FoundPassword 'UiEmbedded31' 15
        Save-Screenshot $win 'zh-light-embedded-done.png'
        Report 'ui_zh_light_embedded_manual_unlock' ($childOk -and ($null -ne $tag)) ("child=$childOk tag=$($null -ne $tag) status=$(Get-PasswordStatus)")
    } catch { Report 'ui_zh_light_embedded_miss_notice' $false $_.Exception.Message } finally { Stop-Preview }
} finally {
    Stop-Preview
    foreach ($key in $oldEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $oldEnv[$key]) }
}
if ($script:failed -gt 0) { exit 1 }
