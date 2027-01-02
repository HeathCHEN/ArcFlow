# Isolated interactive UI regression for the P0-1 projected "planned extraction
# structure" preview. Run only in a disposable interactive Windows VM profile.
param(
    [string]$Artifacts = '',
    [string]$Fixtures = $PSScriptRoot,
    [string]$Engine = $env:ARCFLOW_TEST_7Z,
    [string]$OutDir = '',
    [switch]$IsolatedDesktop
)
$ErrorActionPreference = 'Stop'
if (!$IsolatedDesktop) { throw 'Use -IsolatedDesktop only in a disposable interactive Windows VM profile.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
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
if (!$Engine -or !(Test-Path -LiteralPath $Engine -PathType Leaf)) { throw 'ARCFLOW_TEST_7Z engine is required.' }
$engineDir = (Get-Item -LiteralPath $Engine).DirectoryName
if (!(Test-Path -LiteralPath (Join-Path $engineDir '7z.dll') -PathType Leaf)) { throw '7z.dll missing beside engine.' }
$fx = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Fixtures)
$freshIni = Join-Path $fx 'SmartZip416-fresh.ini'
foreach ($file in $freshIni, (Join-Path $fx 'fixtures\multi.zip'), (Join-Path $fx 'fixtures\nested.zip'),
    (Join-Path $fx 'fixtures\embedded-in-zip.zip'), (Join-Path $fx 'fixtures\secret-header.7z')) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing fixture: $file" }
}
$parent = [IO.Path]::GetTempPath().TrimEnd('\')
$id = [guid]::NewGuid().ToString('N')
if (!$OutDir) { $OutDir = Join-Path $parent "af-preview-ui-$id" }
$OutDir = [IO.Path]::GetFullPath($OutDir)
if (Test-Path -LiteralPath $OutDir) { Remove-Item -LiteralPath $OutDir -Recurse -Force }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$appDir = Join-Path $OutDir 'app'
$outRoot = Join-Path $OutDir 'out'
New-Item -ItemType Directory -Path $appDir, $outRoot -Force | Out-Null
Copy-Item -LiteralPath $exe, $core, $cli -Destination $appDir
$script:failed = 0
$script:preview = $null
$oldEnv = @{}
foreach ($key in 'LOCALAPPDATA', 'APPDATA', 'USERPROFILE', 'TEMP', 'TMP', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY') {
    $oldEnv[$key] = [Environment]::GetEnvironmentVariable($key)
    $value = if ($key -eq 'ARCFLOW_DISABLE_LEGACY_DISCOVERY') { '1' } else {
        [IO.Directory]::CreateDirectory((Join-Path $OutDir $key)).FullName
    }
    [Environment]::SetEnvironmentVariable($key, $value)
}

function Report([string]$name, [bool]$ok, [string]$detail) {
    Write-Output ("CASE|$name|" + $(if ($ok) { 'PASS' } else { 'FAIL' }) + "|$detail")
    if (!$ok) { $script:failed++ }
}

function Set-IniSection([string]$text, [string]$name, [string[]]$lines) {
    $block = "[$name]`r`n" + (($lines | Where-Object { $_ -ne $null }) -join "`r`n") + "`r`n`r`n"
    $pattern = "(?ms)^\[" + [regex]::Escape($name) + "\]\r?\n.*?(?=^\[|\z)"
    if ([regex]::IsMatch($text, $pattern)) {
        return [regex]::Replace($text, $pattern, { param($m) $block }, 1)
    }
    return $text + $block
}

function New-Ini([string]$name, [string]$language, [string]$sameName, [string[]]$renameName,
    [string[]]$renameExt, [string[]]$excludeExt, [string[]]$deleteExp) {
    $text = [IO.File]::ReadAllText($freshIni, [Text.Encoding]::UTF8)
    $text = [regex]::Replace($text, '(?m)^zipDir=.*$', { "zipDir=$engineDir" })
    $text = [regex]::Replace($text, '(?m)^targetDir=.*$', { "targetDir=$outRoot" })
    if ($text -match '(?m)^extractToSameNameFolder=') {
        $text = $text -replace '(?m)^extractToSameNameFolder=.*$', "extractToSameNameFolder=$sameName"
    } else {
        $text = [regex]::Replace($text, '(?m)^\[set\]\r?\n', "[set]`r`nextractToSameNameFolder=$sameName`r`n", 1)
    }
    $text = $text -replace '(?m)^(previewCache|previewAutoProbe|embeddedAuto|passProbeEnabled|delSource|delWhenHasPass|delIntermediate|delAfterCopy|watchEnabled|winrarFallback|bsdtarFallback|resultNotify|openFolderAfter)=.*$', '$1=0'
    $text = $text -replace '(?m)^previewAutoProbe=0\s*$', 'previewAutoProbe=1'
    $text = $text -replace '(?m)^embeddedAuto=0\s*$', 'embeddedAuto=1'
    $text = $text -replace '(?m)^language=.*$', "language=$language"
    $text = Set-IniSection $text 'renameName' $renameName
    $text = Set-IniSection $text 'renameExt' $renameExt
    $text = Set-IniSection $text 'excludeExt' $excludeExt
    $text = Set-IniSection $text 'deleteExp' $deleteExp
    $path = Join-Path $appDir 'ArcFlow.ini'
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
    return $path
}

function Stop-Preview {
    if ($script:preview) {
        try {
            if (!$script:preview.HasExited) {
                $script:preview.CloseMainWindow() | Out-Null
                if (!$script:preview.WaitForExit(4000)) { $script:preview.Kill() }
            }
        } catch { }
        $script:preview = $null
    }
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
            if ($proc.MainWindowTitle -eq 'ArcFlow - 解压前预览') {
                return [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
            }
            return [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
        }
    }
    throw '未找到预览窗口'
}

function Get-Texts($win) {
    $list = @()
    try {
        $all = $win.FindAll($types::Descendants, [Windows.Automation.Condition]::TrueCondition)
        foreach ($el in $all) {
            try {
                $name = $el.Current.Name
                if ($name) { $list += [string]$name }
            } catch { }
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

function Wait-Condition([scriptblock]$test, [int]$seconds = 20) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $test) { return $true } } catch { }
        Start-Sleep -Milliseconds 250
    }
    try { return [bool](& $test) } catch { return $false }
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

try {
    $multi = Join-Path $OutDir 'multi.zip'
    $nested = Join-Path $OutDir 'nested.zip'
    $embed = Join-Path $OutDir 'embedded-in-zip.zip'
    $hp = Join-Path $OutDir 'secret-header.7z'
    $pkgTarGz = Join-Path $OutDir 'pkg.tar.gz'
    Copy-Item -LiteralPath (Join-Path $fx 'fixtures\multi.zip') $multi
    Copy-Item -LiteralPath (Join-Path $fx 'fixtures\nested.zip') $nested
    Copy-Item -LiteralPath (Join-Path $fx 'fixtures\embedded-in-zip.zip') $embed
    Copy-Item -LiteralPath (Join-Path $fx 'fixtures\secret-header.7z') $hp
    Copy-Item -LiteralPath $multi $pkgTarGz

    # ---------- 1) Chinese projected tree with rename/exclude rules ----------
    try {
        $null = New-Ini 'zh' 'zh-CN' '0' @('1=a<--->x') @('1=txt<--->md') @('1=tmp') @('1=^drop')
        $win = Start-Preview $multi
        $okTree = Wait-Condition { (Find-TreeItem $win 'x.md') -and (Find-TreeItem $win 'b.md') } 25
        Start-Sleep -Milliseconds 800
        $texts = Get-Texts $win
        $joined = $texts -join "`n"
        $rawGone = !(Find-TreeItem $win 'a.txt') -and !(Find-TreeItem $win 'b.txt')
        $summaryOk = ($joined -match '2 个文件') -and ($joined -match '解压后 10 字节') -and ($joined -match '未加密')
        $detailOk = $joined -match '包内顶层 2 项（0 个文件夹、2 个文件）'
        $hintOk = ($joined -match '预计结构按当前解压设置计算') -and ($joined -match '已应用改名：a\.txt → x\.md；b\.txt → b\.md')
        $destVal = ''
        $destCond = New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '目标路径')
        $destEl = $win.FindFirst($types::Descendants, $destCond)
        if ($destEl) {
            try {
                $vp = $null
                if ($destEl.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) { $destVal = $vp.Current.Value }
            } catch { }
            if (!$destVal) { $destVal = $destEl.Current.Name }
        }
        $destOk = $destVal -eq $outRoot
        if ($okTree) {
            $item = Find-TreeItem $win 'x.md'
            $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            Start-Sleep -Milliseconds 300
            $btn = Find-Button $win '解压此文件'
            $btnOk = [bool]$btn -and $btn.Current.IsEnabled
            if ($btnOk) { $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            $extracted = $btnOk -and (Wait-Condition { Test-Path -LiteralPath (Join-Path $outRoot 'x.md') } 20)
            $rawNotExtracted = !(Test-Path -LiteralPath (Join-Path $outRoot 'a.txt'))
        } else {
            $extracted = $false
            $rawNotExtracted = $false
        }
        Save-Screenshot $win 'zh-projected.png'
        Report 'ui_zh_projected_tree_rules' ($okTree -and $rawGone) ("tree=$okTree rawGone=$rawGone texts=" + ($joined -replace "`r?`n", ' / '))
        Report 'ui_zh_summary_detail_hint' ($summaryOk -and $detailOk -and $hintOk) ("summary=$summaryOk detail=$detailOk hint=$hintOk")
        Report 'ui_zh_target_path_smart' $destOk ("dest=[$destVal] expected=[$outRoot]")
        Report 'ui_zh_extract_file_uses_projected_name' ($extracted -and $rawNotExtracted) ("extracted=$extracted rawNotExtracted=$rawNotExtracted")
        if (Test-Path -LiteralPath (Join-Path $outRoot 'x.md')) { Remove-Item -LiteralPath (Join-Path $outRoot 'x.md') -Force }
    } catch {
        Report 'ui_zh_projected_tree_rules' $false $_.Exception.Message
    } finally { Stop-Preview }

    # ---------- 2) Same-name folder target path for compound .tar.gz suffix ----------
    try {
        $null = New-Ini 'same' 'zh-CN' '1' @('1=') @('1=') @('1=') @('1=')
        $win = Start-Preview $pkgTarGz
        $folderCond = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::TreeItem)),
            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, 'pkg\')))
        $okFolder = Wait-Condition {
            $f = $win.FindFirst($types::Descendants, $folderCond)
            return [bool]$f
        } 25
        $expectedDest = Join-Path $outRoot 'pkg'
        $texts = Get-Texts $win
        $destOk = ($texts -contains $expectedDest)
        Save-Screenshot $win 'zh-same-name-tar-gz.png'
        Report 'ui_zh_same_name_folder_tar_gz' ($okFolder -and $destOk) ("folder=$okFolder destOk=$destOk expected=$expectedDest")
    } catch {
        Report 'ui_zh_same_name_folder_tar_gz' $false $_.Exception.Message
    } finally { Stop-Preview }

    # ---------- 3) English preview strings ----------
    $outRootEn = Join-Path $OutDir 'out-en'
    New-Item -ItemType Directory -Path $outRootEn -Force | Out-Null
    $outRoot = $outRootEn
    try {
        $null = New-Ini 'en' 'en' '0' @('1=a<--->x') @('1=txt<--->md') @('1=tmp') @('1=^drop')
        $win = Start-Preview $multi
        $okTree = Wait-Condition { (Find-TreeItem $win 'x.md') -and (Find-TreeItem $win 'b.md') } 25
        Start-Sleep -Milliseconds 800
        $texts = Get-Texts $win
        $joined = $texts -join "`n"
        $treeLabel = ''
        $treeEl = $win.FindFirst($types::Descendants, (New-Object Windows.Automation.PropertyCondition(
            $uia::ControlTypeProperty, [Windows.Automation.ControlType]::Tree)))
        if ($treeEl) { $treeLabel = $treeEl.Current.Name }
        $summaryOk = ($joined -match '2 file\(s\)') -and ($joined -match 'Extracted size 10 B') -and ($joined -match 'Not encrypted')
        $detailOk = $joined -match '2 item\(s\) at archive root \(0 folder\(s\), 2 file\(s\)\)'
        $hintOk = ($joined -match 'Planned structure is calculated from current extraction settings') -and ($joined -match 'Rename applied: a\.txt → x\.md; b\.txt → b\.md')
        $cjk = @($texts | Where-Object { $_ -match '[\u4e00-\u9fff]' })
        Save-Screenshot $win 'en-projected.png'
        Report 'ui_en_projected_tree' ($okTree -and $treeLabel -eq 'Planned extraction structure') ("tree=$okTree label=[$treeLabel]")
        Report 'ui_en_summary_detail_hint' ($summaryOk -and $detailOk -and $hintOk) ("summary=$summaryOk detail=$detailOk hint=$hintOk")
        Report 'ui_en_no_untranslated_chinese' ($cjk.Count -eq 0) ("cjk=" + ($cjk -join ' | '))
    } catch {
        Report 'ui_en_projected_tree' $false $_.Exception.Message
    } finally { Stop-Preview }
    $outRoot = Join-Path $OutDir 'out'

    # ---------- 4) Locked encrypted preview placeholder and unlock ----------
    try {
        $null = New-Ini 'locked' 'zh-CN' '0' @('1=') @('1=') @('1=') @('1=')
        $win = Start-Preview $hp
        $lockedCond = New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '需要密码才能查看目录')
        $okLocked = Wait-Condition { [bool]$win.FindFirst($types::Descendants, $lockedCond) } 25
        $unlockBtn = Find-Button $win '输入密码预览'
        $btnOk = [bool]$unlockBtn
        if ($btnOk) {
            $unlockBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 600
            $pwOwner = [Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, [int]$script:preview.Id)
            $pwEditCond = New-Object Windows.Automation.AndCondition(
                (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)),
                (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '密码')))
            $pwEdit = $null
            $deadline = [DateTime]::UtcNow.AddSeconds(8)
            while ([DateTime]::UtcNow -lt $deadline -and !$pwEdit) {
                $windows = $uia::RootElement.FindAll($types::Children, $pwOwner)
                foreach ($w in $windows) {
                    $pwEdit = $w.FindFirst($types::Descendants, $pwEditCond)
                    if ($pwEdit) { break }
                }
                if (!$pwEdit) { Start-Sleep -Milliseconds 200 }
            }
            if ($pwEdit) {
                $pwEdit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('ArcFlowPass!')
                $okBtn = Find-Button $win '确定'
                if (!$okBtn) {
                    $windows = $uia::RootElement.FindAll($types::Children, $pwOwner)
                    foreach ($w in $windows) {
                        $okCond = New-Object Windows.Automation.AndCondition(
                            (New-Object Windows.Automation.PropertyCondition($uia::ControlTypeProperty, [Windows.Automation.ControlType]::Button)),
                            (New-Object Windows.Automation.PropertyCondition($uia::NameProperty, '确定')))
                        $okBtn = $w.FindFirst($types::Descendants, $okCond)
                        if ($okBtn) { break }
                    }
                }
                if ($okBtn) { $okBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            }
        }
        $unlocked = Wait-Condition { [bool](Find-TreeItem $win 'a.txt') } 25
        Save-Screenshot $win 'zh-locked-unlocked.png'
        Report 'ui_zh_locked_unlock_placeholder' ($okLocked -and $btnOk -and $unlocked) ("locked=$okLocked button=$btnOk unlocked=$unlocked")
    } catch {
        Report 'ui_zh_locked_unlock_placeholder' $false $_.Exception.Message
    } finally { Stop-Preview }

    # ---------- 5) Nested and embedded auto-expansion ----------
    try {
        $null = New-Ini 'nested' 'zh-CN' '0' @('1=') @('1=') @('1=') @('1=')
        $win = Start-Preview $nested
        $nestedOk = Wait-Condition { (Find-TreeItem $win 'inner.zip') -and (Find-TreeItem $win 'deep.txt') } 30
        Save-Screenshot $win 'zh-nested.png'
        Report 'ui_zh_nested_auto_expand' $nestedOk ("nested=$nestedOk")
    } catch {
        Report 'ui_zh_nested_auto_expand' $false $_.Exception.Message
    } finally { Stop-Preview }
    try {
        $win = Start-Preview $embed
        $embedOk = Wait-Condition { [bool](Find-TreeItem $win 'a.txt') } 35
        Save-Screenshot $win 'zh-embedded.png'
        Report 'ui_zh_embedded_auto_expand' $embedOk ("embedded=$embedOk")
    } catch {
        Report 'ui_zh_embedded_auto_expand' $false $_.Exception.Message
    } finally { Stop-Preview }

    try {
        $null = New-Ini 'confirm' 'zh-CN' '0' @('1=') @('1=') @('1=') @('1=')
        $inert = Join-Path $OutDir 'empty.cmd'
        $risk = Join-Path $OutDir 'confirm.zip'
        [IO.File]::WriteAllBytes($inert, [byte[]]@())
        Compress-Archive -LiteralPath $inert -DestinationPath $risk
        $win = Start-Preview $risk
        if (!(Wait-Condition { Find-TreeItem $win 'empty.cmd' })) { throw 'Missing inert test entry' }
        (Find-TreeItem $win 'empty.cmd').GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        $open = Find-Button $win '直接打开'
        $open.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $owner = [Windows.Automation.PropertyCondition]::new($uia::ProcessIdProperty, [int]$script:preview.Id)
        $confirmed = Wait-Condition {
            foreach ($w in $uia::RootElement.FindAll($types::Children, $owner)) {
                if (((Get-Texts $w) -join "`n") -match '此文件可能运行程序') {
                    (Find-Button $w '取消').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                    return $true
                }
            }
            return $false
        }
        Report 'ui_cancel_direct_open' ($confirmed -and !$script:preview.HasExited) "confirmed=$confirmed"
    } catch {
        Report 'ui_cancel_direct_open' $false $_.Exception.Message
    } finally { Stop-Preview }

    try {
        $win = Start-Preview $multi
        if (!(Wait-Condition { Find-TreeItem $win 'a.txt' })) { throw 'Missing original entry' }
        (Find-Button $win '智能解压').GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        $closed = $script:preview.WaitForExit(8000)
        $logged = Wait-Condition {
            [IO.File]::ReadAllText((Join-Path $appDir 'ArcFlow.log')).Contains($multi) -and
                (Test-Path -LiteralPath (Join-Path $outRoot 'a.txt')) -and
                (Test-Path -LiteralPath (Join-Path $outRoot 'b.txt'))
        }
        Report 'ui_smart_extract_starts_logged_task' ($closed -and $logged) "closed=$closed logged=$logged"
    } catch {
        Report 'ui_smart_extract_starts_logged_task' $false $_.Exception.Message
    } finally { Stop-Preview }
} finally {
    Stop-Preview
    foreach ($key in $oldEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $oldEnv[$key]) }
    try {
        $resolved = (Resolve-Path -LiteralPath $OutDir).Path
        if ($resolved.StartsWith($parent + '\af-preview-ui-', [StringComparison]::OrdinalIgnoreCase)) {
            # Keep screenshots/logs under OutDir; tests clean their own fixtures elsewhere.
        }
    } catch { }
}
if ($script:failed -gt 0) { exit 1 }
exit 0
