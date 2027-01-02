# item 553 UI verification: unprotected result notification / task detail / pipeline / log
# show the real archive password; enabling vault protection masks everything with *** and
# only the existing Show password + unlock flow reveals it. Covers zh-CN/English,
# light/dark, vault protection off/on. Runs on the disposable SmartZipTest553 VM payload.
param(
    [string]$Artifacts = '',
    [string]$Engine = '',
    [string]$Evidence = ''
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ArcFlow553Native {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
"@

$base = Split-Path -Parent $PSScriptRoot
if (!$Artifacts) { $Artifacts = Join-Path $base 'bin' }
$Artifacts = (Resolve-Path -LiteralPath $Artifacts).Path
if (!$Engine) { $Engine = Join-Path $Artifacts '7-zip\7z.exe' }
if ($Engine -and (Test-Path -LiteralPath $Engine -PathType Container)) { $Engine = Join-Path $Engine '7z.exe' }
if (!$Engine -or !(Test-Path -LiteralPath $Engine -PathType Leaf)) { throw ('缺少 7z.exe：' + $Engine) }
$engineDir = Split-Path -Parent $Engine
if (!$Evidence) { $Evidence = Join-Path $base 'out' }
New-Item -ItemType Directory -Path $Evidence -Force | Out-Null
$exeSource = Join-Path $Artifacts 'ArcFlow.exe'
$coreSource = Join-Path $Artifacts 'ArcFlow.Core.dll'
$settingsSource = Join-Path $Artifacts 'ArcFlow.Settings.exe'
foreach ($required in @($exeSource, $coreSource, $settingsSource)) {
    if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw ('缺少程序文件：' + $required) }
}
if (-not ('ArcFlow.Core.Passwords.PasswordVault' -as [type])) { Add-Type -Path $coreSource }

$work = Join-Path $base 'work553'
if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Path $work -Force | Out-Null
$local = New-Item -ItemType Directory -Path (Join-Path $work 'local') -Force
$roaming = New-Item -ItemType Directory -Path (Join-Path $work 'roaming') -Force
[Environment]::SetEnvironmentVariable('LOCALAPPDATA', $local.FullName)
[Environment]::SetEnvironmentVariable('APPDATA', $roaming.FullName)
[Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_LEGACY_DISCOVERY', '1')
[Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_CLIPBOARD', '1')

$archivePassword = 'BAKJ553'
$vaultPassword = 'VaultPass553'
$passes = 0
$started = New-Object System.Collections.Generic.List[System.Diagnostics.Process]

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output ("PASS " + $name)
}

function Seal-Vault([string]$library, [string]$password, [string]$mode) {
    $salt = New-Object byte[] 16
    for ($i = 0; $i -lt 16; $i++) { $salt[$i] = [byte]($i * 7 + 3) }
    $cred = [ArcFlow.Core.Passwords.PasswordVault]::Derive($password, $salt)
    return [ArcFlow.Core.Passwords.PasswordVault]::Seal($library, $cred, $mode)
}

function New-Archive([string]$sourceDir, [string]$zip, [string]$password) {
    New-Item -ItemType Directory -Path $sourceDir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $sourceDir 'payload553.txt'), 'item 553 synthetic password display payload', (New-Object Text.UTF8Encoding($false)))
    & $Engine a -tzip ("-p" + $password) -mem=AES256 -y $zip (Join-Path $sourceDir 'payload553.txt') | Out-Null
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $zip)) { throw '无法创建合成加密压缩包' }
}

function New-App([string]$name, [string]$lang, [string]$appearance, [bool]$protected) {
    $app = Join-Path $work $name
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    Copy-Item -LiteralPath $exeSource, $coreSource, $settingsSource -Destination $app -Force
    $library = "[password]`r`n1=$archivePassword`r`n[temp]`r`nlastPass=$archivePassword`r`n"
    $ini = "[set]`r`nzipDir=$engineDir`r`nresultNotify=1`r`nopenFolderAfter=0`r`nhideRunSize=99999`r`n"
    $ini += "watchEnabled=0`r`nwatchAuto=0`r`nwatchSilent=1`r`nwatchNotifyEnabled=0`r`n"
    $ini += "passProbeEnabled=1`r`nautoAddPass=0`r`ndynamicPassSort=0`r`nautoRemovePass=0`r`n"
    $ini += "winrarFallback=0`r`nbsdtarFallback=0`r`nextractPrecheck=0`r`nmojibakeFix=0`r`n"
    $ini += "delSource=0`r`ndelWhenHasPass=0`r`ndelIntermediate=0`r`ndelAfterCopy=0`r`n"
    $ini += "autoUpdate=0`r`nappearance=$appearance`r`nlanguage=$lang`r`n"
    if ($protected) { $ini += "`r`n" + (Seal-Vault $library $vaultPassword 'ask') }
    else { $ini += "`r`n" + $library }
    [IO.File]::WriteAllText((Join-Path $app 'ArcFlow.ini'), $ini, (New-Object Text.UTF8Encoding($false)))
    return $app
}

function Get-ProcessWindows([int]$processId) {
    $owner = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)
    $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
        [System.Windows.Automation.TreeScope]::Children, $owner)
    $list = New-Object System.Collections.ArrayList
    $winCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    foreach ($win in $roots) {
        [void]$list.Add($win)
        try {
            foreach ($child in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $winCond)) {
                [void]$list.Add($child)
            }
        } catch { }
    }
    return $list
}

function Wait-Window($proc, [string[]]$titles, [int]$timeoutMs = 25000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            $name = ''
            try { $name = [string]$win.Current.Name } catch { continue }
            foreach ($t in $titles) {
                if ($name -like "*$t*") { return $win }
            }
        }
        $proc.Refresh()
        if ($proc.HasExited) { throw ("进程提前退出，等待窗口失败：" + ($titles -join '/') + " exit=" + $proc.ExitCode) }
        Start-Sleep -Milliseconds 120
    }
    throw ("等待窗口超时：" + ($titles -join '/'))
}

function Find-ByName($root, [string]$name, $type = $null) {
    if ($type) {
        $cond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $type)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
        return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    }
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $name)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-Any($root, [string[]]$names, $type = $null) {
    foreach ($n in $names) {
        $el = Find-ByName $root $n $type
        if ($el) { return $el }
    }
    return $null
}

function Get-Names($root) {
    $names = @()
    try {
        foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition)) {
            try {
                $n = [string]$e.Current.Name
                if ($n) { $names += $n }
            } catch { }
        }
    } catch { }
    return $names
}

function Bring-Front($window) {
    try {
        $hwnd = [IntPtr]$window.Current.NativeWindowHandle
        [void][ArcFlow553Native]::ShowWindow($hwnd, 9)
        [void][ArcFlow553Native]::SetForegroundWindow($hwnd)
    } catch { }
    Start-Sleep -Milliseconds 300
}

function Save-Window($window, [string]$name) {
    Bring-Front $window
    $rect = $window.Current.BoundingRectangle
    if ($rect.Width -le 0 -or $rect.Height -le 0) { throw ('窗口截图尺寸无效：' + $name) }
    $image = New-Object Drawing.Bitmap ([int]$rect.Width), ([int]$rect.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, $image.Size)
        $image.Save((Join-Path $Evidence ($name + '.png')), [Drawing.Imaging.ImageFormat]::Png)
        (Get-Names $window) -join ' | ' | Out-File (Join-Path $Evidence ($name + '.txt')) -Encoding utf8
    } finally { $graphics.Dispose(); $image.Dispose() }
}

function Read-TextValue($element) {
    $value = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        return [string]$value.Current.Value
    }
    $text = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$text)) {
        return [string]$text.DocumentRange.GetText(-1)
    }
    return ''
}

function Get-SummaryText($window) {
    $box = Find-Any $window @('结果摘要', 'Result summary')
    if ($box) { return Read-TextValue $box }
    $editCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    foreach ($cand in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $editCond)) {
        try {
            $v = Read-TextValue $cand
            if ($v -like '*最终结果*' -or $v -like '*Final result*') { return $v }
        } catch { }
    }
    throw '找不到结果摘要文本'
}

function Invoke-Button($root, [string[]]$names) {
    $btn = Find-Any $root $names ([System.Windows.Automation.ControlType]::Button)
    if (!$btn) { throw ('找不到按钮：' + ($names -join '/')) }
    for ($i = 0; $i -lt 30; $i++) {
        if ($btn.Current.IsEnabled) { break }
        Start-Sleep -Milliseconds 100
    }
    $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Set-PasswordBox($root, [string[]]$names, [string]$text) {
    $box = $null
    if ($names) { $box = Find-Any $root $names ([System.Windows.Automation.ControlType]::Edit) }
    if (!$box) {
        $editCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
        foreach ($cand in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $editCond)) {
            try { if ($cand.Current.IsPassword) { $box = $cand; break } } catch { }
        }
    }
    if (!$box) { throw '找不到密码输入框' }
    $value = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        $value.SetValue($text)
    } else {
        Bring-Front $root
        $box.SetFocus()
        Start-Sleep -Milliseconds 200
        [System.Windows.Forms.SendKeys]::SendWait($text)
    }
    Start-Sleep -Milliseconds 200
}

function Close-ResultWindow($window) {
    Invoke-Button $window @('确定', 'OK')
}

function Wait-ProcessExit($proc, [int]$timeoutMs = 20000) {
    if (!$proc.WaitForExit($timeoutMs)) {
        try { $proc.Kill() } catch { }
        throw 'ArcFlow 进程未在预期时间内退出'
    }
}

function Run-Extraction([string]$app, [string]$zip, [string]$outDir, [bool]$protected, [string]$shotName, [string]$lang) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    $argsLine = 'x --notify=on --open-folder=off --output="' + $outDir + '" "' + $zip + '"'
    $proc = Start-Process -FilePath (Join-Path $app 'ArcFlow.exe') -ArgumentList $argsLine -WorkingDirectory $app -PassThru
    $script:started.Add($proc)
    if ($protected) {
        $unlock = Wait-Window $proc @('ArcFlow - 解锁密码库', 'ArcFlow - Unlock password library')
        Set-PasswordBox $unlock @('密码', 'Password') $vaultPassword
        Invoke-Button $unlock @('确定', 'OK')
    }
    $resultWindow = Wait-Window $proc @('ArcFlow - 解压结果通知', 'ArcFlow - Extraction result') 60000
    $summary = Get-SummaryText $resultWindow
    Save-Window $resultWindow $shotName
    Close-ResultWindow $resultWindow
    Wait-ProcessExit $proc
    return $summary
}

function Run-TaskList([string]$app, [string]$caseName, [string]$lang, [bool]$protected) {
    $en = $lang -eq 'en'
    $p = Start-Process -FilePath (Join-Path $app 'ArcFlow.Settings.exe') -WorkingDirectory $app -ArgumentList '--task-list' -PassThru
    $script:started.Add($p)
    try {
        $window = $null
        for ($i = 0; $i -lt 80 -and !$window; $i++) {
            Start-Sleep -Milliseconds 250
            $p.Refresh()
            if ($p.MainWindowHandle -eq [IntPtr]::Zero) { continue }
            try { $window = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle) } catch { $window = $null }
        }
        if (!$window) { throw '设置窗口未出现' }
        $row = $null
        for ($i = 0; $i -lt 80 -and !$row; $i++) {
            Start-Sleep -Milliseconds 200
            $row = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
                (New-Object System.Windows.Automation.PropertyCondition(
                    [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                    [System.Windows.Automation.ControlType]::DataItem)))
        }
        if (!$row) { throw '任务列表未出现任务行' }
        $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 900
        $pipelineNames = @('任务流水线', 'Task pipeline')
        $pipeline = $null
        $pipelineText = ''
        $deadline = [DateTime]::UtcNow.AddMilliseconds(15000)
        while ([DateTime]::UtcNow -lt $deadline) {
            $pipeline = Find-Any $window $pipelineNames
            if ($pipeline) {
                $pipelineText = (Get-Names $pipeline) -join ' | '
                $expected = if ($protected) { if ($en) { 'Password ***' } else { '密码 ***' } }
                    else { if ($en) { 'Password ' + $archivePassword } else { '密码 ' + $archivePassword } }
                if ($pipelineText.Contains($expected)) { break }
            }
            Start-Sleep -Milliseconds 200
        }
        if (!$pipeline) { throw '找不到任务流水线视图' }
        if (!$pipelineText) { $pipelineText = (Get-Names $pipeline) -join ' | ' }
        $expected = if ($protected) { if ($en) { 'Password ***' } else { '密码 ***' } }
            else { if ($en) { 'Password ' + $archivePassword } else { '密码 ' + $archivePassword } }
        Check ($caseName + ' pipeline password') ($pipelineText.Contains($expected)) $pipelineText
        if ($protected) {
            Check ($caseName + ' pipeline masked') (!$pipelineText.Contains($archivePassword)) $pipelineText
        }
        Save-Window $window ($caseName + '-pipeline')

        # Raw log detail tab.
        $toggle = Find-Any $window @('显示原始日志', 'Show raw log')
        if (!$toggle) { throw '找不到显示原始日志开关' }
        $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 700
        $raw = Find-Any $window @('任务文字详情', 'Task text details')
        if (!$raw) { throw '找不到任务文字详情' }
        $detail = Read-TextValue $raw
        if ($protected) {
            Check ($caseName + ' raw log masked') ($detail.Contains('密码: ***') -and !$detail.Contains($archivePassword)) $detail
        } else {
            Check ($caseName + ' raw log plaintext') ($detail.Contains('密码: ' + $archivePassword)) $detail
        }
        Save-Window $window ($caseName + '-log')

        $showButton = Find-Any $window @('显示密码', 'Show password') ([System.Windows.Automation.ControlType]::Button)
        $showVisible = $false
        if ($showButton) {
            try {
                $showVisible = !$showButton.Current.IsOffscreen -and $showButton.Current.BoundingRectangle.Width -gt 0
            } catch { $showVisible = $false }
        }
        if ($protected) {
            Check ($caseName + ' show password button visible') $showVisible ''
            if (!$showVisible) { throw '受保护任务详情没有显示密码按钮' }
            $showButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            # Wait for the password-entry dialog owned by the settings process.
            $entry = $null
            $deadline = [DateTime]::UtcNow.AddMilliseconds(8000)
            while ([DateTime]::UtcNow -lt $deadline -and !$entry) {
                foreach ($w in Get-ProcessWindows $p.Id) {
                    try {
                        if ($w.Current.NativeWindowHandle -eq $window.Current.NativeWindowHandle) { continue }
                    } catch { continue }
                    $editCond = New-Object System.Windows.Automation.PropertyCondition(
                        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
                    $pwd = $null
                    try {
                        foreach ($c in $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $editCond)) {
                            if ($c.Current.IsPassword) { $pwd = $c; break }
                        }
                    } catch { }
                    if ($pwd) { $entry = $w; break }
                }
                if (!$entry) { Start-Sleep -Milliseconds 150 }
            }
            if (!$entry) { throw '显示密码解锁对话框未出现' }
            Save-Window $entry ($caseName + '-reveal-prompt')
            Set-PasswordBox $entry @() $vaultPassword
            # Invoke the primary action: Show / 确定 (never Cancel/取消).
            $action = $null
            $btnCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
            foreach ($b in $entry.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)) {
                $name = ''
                try { $name = [string]$b.Current.Name } catch { continue }
                if ($name -in @('取消', 'Cancel', '关闭', 'Close')) { continue }
                $action = $b
                break
            }
            if (!$action) { throw '找不到显示按钮' }
            $action.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $message = $null
            $deadline = [DateTime]::UtcNow.AddMilliseconds(10000)
            while ([DateTime]::UtcNow -lt $deadline -and !$message) {
                foreach ($w in Get-ProcessWindows $p.Id) {
                    try {
                        if ($w.Current.NativeWindowHandle -eq $window.Current.NativeWindowHandle) { continue }
                        if ($w.Current.Name -like '*显示任务密码*' -or $w.Current.Name -like '*Show task password*') { continue }
                        if ((Get-Names $w) -join '|' -match [regex]::Escape($archivePassword)) { $message = $w; break }
                    } catch { }
                }
                if (!$message) { Start-Sleep -Milliseconds 150 }
            }
            if (!$message) { throw '任务密码窗口未显示原始密码' }
            Save-Window $message ($caseName + '-reveal')
            Invoke-Button $message @('确定', 'OK')
            Start-Sleep -Milliseconds 300
        } else {
            Check ($caseName + ' show password button hidden') (!$showVisible) ''
        }
    } finally {
        if (!$p.HasExited) {
            try { [void]$p.CloseMainWindow() } catch { }
            if (!$p.WaitForExit(3000)) { try { $p.Kill() } catch { } }
        }
    }
}

function Check-AppLog([string]$app, [string]$caseName, [bool]$protected) {
    $logPath = Join-Path $app 'ArcFlow.log'
    $text = if (Test-Path -LiteralPath $logPath) { [IO.File]::ReadAllText($logPath, [Text.Encoding]::UTF8) } else { '' }
    if ($protected) {
        Check ($caseName + ' task log sealed') (!$text.Contains($archivePassword) -and $text.Contains('密码模式: ask') -and $text.Contains('密码条目:')) $text
    } else {
        Check ($caseName + ' task log plaintext') ($text.Contains('密码: ' + $archivePassword)) $text
    }
}

try {
    $zip = Join-Path $work 'synthetic553.zip'
    New-Archive (Join-Path $work 'src') $zip $archivePassword

    $cases = @(
        @{ Name = 'unprotected-zh-light'; Lang = 'zh-CN'; Appearance = 'light'; Protected = $false },
        @{ Name = 'unprotected-en-dark'; Lang = 'en'; Appearance = 'dark'; Protected = $false },
        @{ Name = 'protected-zh-light'; Lang = 'zh-CN'; Appearance = 'light'; Protected = $true },
        @{ Name = 'protected-en-dark'; Lang = 'en'; Appearance = 'dark'; Protected = $true }
    )
    foreach ($case in $cases) {
        $en = $case.Lang -eq 'en'
        $app = New-App $case.Name $case.Lang $case.Appearance $case.Protected
        $outDir = Join-Path $work ($case.Name + '-out')
        $summary = Run-Extraction $app $zip $outDir $case.Protected ($case.Name + '-result') $case.Lang
        if ($en) {
            if ($case.Protected) {
                Check ($case.Name + ' result masked') ($summary.Contains('Password: ***') -and !$summary.Contains($archivePassword)) $summary
            } else {
                Check ($case.Name + ' result plaintext') ($summary.Contains('Password: ' + $archivePassword)) $summary
            }
        } else {
            if ($case.Protected) {
                Check ($case.Name + ' result masked') ($summary.Contains('密码：***') -and !$summary.Contains($archivePassword)) $summary
            } else {
                Check ($case.Name + ' result plaintext') ($summary.Contains('密码：' + $archivePassword)) $summary
            }
        }
        Check-AppLog $app $case.Name $case.Protected
        Run-TaskList $app $case.Name $case.Lang $case.Protected
    }

    Write-Output ("ALL PASS item553 password display UI cases=" + $cases.Count + " passes=" + $passes)
} finally {
    foreach ($proc in $started) {
        try { if (!$proc.HasExited) { $proc.Kill() } } catch { }
    }
}
