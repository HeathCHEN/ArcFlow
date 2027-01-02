# item 514 real UI smoke: interactive Smart Extract password/result/progress flows,
# silent contracts, vault unlock/remember, hideRunSize/resultNotify/openFolderAfter,
# failure visibility, multi-input and the registered right-click command.
# Runs isolated temp copies of the given artifacts on an interactive test desktop.
param(
    [string]$Artifacts = '',
    [string]$Engine = '',
    [string]$Evidence = '',
    [switch]$KeepTemp
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ArcFlowTestNative {
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
}
"@
if (!$Artifacts) { $Artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts' }
$Artifacts = (Resolve-Path -LiteralPath $Artifacts).Path
if (!$Engine) { $Engine = $env:ARCFLOW_TEST_7Z }
if ($Engine -and (Test-Path -LiteralPath $Engine -PathType Container)) { $Engine = Join-Path $Engine '7z.exe' }
if (!$Engine -or !(Test-Path -LiteralPath $Engine -PathType Leaf)) { throw '缺少 7z.exe（传入 -Engine 或设置 ARCFLOW_TEST_7Z）' }
$engineDir = Split-Path -Parent $Engine
$exeSource = Join-Path $Artifacts 'ArcFlow.exe'
$coreSource = Join-Path $Artifacts 'ArcFlow.Core.dll'
if (!(Test-Path -LiteralPath $exeSource) -or !(Test-Path -LiteralPath $coreSource)) { throw 'artifacts 缺少 ArcFlow.exe / ArcFlow.Core.dll' }
$fixtures = Join-Path (Split-Path -Parent $PSScriptRoot) 'tests\fixtures'
if (!(Test-Path -LiteralPath $fixtures)) { $fixtures = Join-Path $PSScriptRoot 'fixtures' }
$secretHeader = Join-Path $fixtures 'secret-header.7z'
$sampleZip = Join-Path $fixtures 'sample.zip'
$bigSecret = Join-Path $fixtures 'big-secret.7z'
$splitFirst = Join-Path $fixtures 'num.7z.001'
foreach ($required in @($secretHeader, $sampleZip, $bigSecret, $splitFirst)) {
    if (!(Test-Path -LiteralPath $required)) { throw ('缺少测试夹具：' + $required) }
}
if (-not ('ArcFlow.Core.Config.ConfigSnapshot' -as [type])) { Add-Type -Path $coreSource }
$baseTemp = [IO.Path]::GetTempPath().TrimEnd('\')
$tmp = Join-Path $baseTemp ('af-item514-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$oldEnv = @{}
$started = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
$passes = 0

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output "PASS $name"
}

function Write-Ini([string]$app, [string]$extra = '', [int]$hideRunSize = 0, [int]$resultNotify = 1, [int]$openFolderAfter = 0) {
    $ini = "[set]`r`nzipDir=$engineDir`r`n"
    $ini += "hideRunSize=$hideRunSize`r`nresultNotify=$resultNotify`r`nopenFolderAfter=$openFolderAfter`r`n"
    $ini += "watchEnabled=0`r`nwatchAuto=0`r`nwatchSilent=1`r`nwatchNotifyEnabled=0`r`n"
    $ini += "watchNotifyStartup=0`r`nwatchNotifyExtractStart=0`r`nwatchNotifyExtractDone=0`r`n"
    $ini += "delSource=0`r`ndelWhenHasPass=0`r`ndelIntermediate=0`r`ndelAfterCopy=0`r`n"
    $ini += "passProbeEnabled=1`r`nwinrarFallback=0`r`nbsdtarFallback=0`r`nextractPrecheck=0`r`n"
    $ini += "mojibakeFix=0`r`nlanguage=zh-CN`r`ncompactSettings=1`r`n" + $extra
    [IO.File]::WriteAllText((Join-Path $app 'ArcFlow.ini'), $ini, (New-Object Text.UTF8Encoding($false)))
}

function New-App([string]$name, [string]$extra = '', [int]$hideRunSize = 0, [int]$resultNotify = 1, [int]$openFolderAfter = 0) {
    $app = Join-Path $tmp $name
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    Copy-Item -LiteralPath $exeSource, $coreSource -Destination $app
    Write-Ini $app $extra $hideRunSize $resultNotify $openFolderAfter
    return $app
}

function New-SealedVault([string]$mode, [string]$outFile) {
    $scriptPath = Join-Path $tmp ('vault-' + [guid]::NewGuid().ToString('N') + '.ps1')
    $code = @'
Add-Type -Path '__CORE__'
$salt = New-Object byte[] 16
for ($i=0; $i -lt 16; $i++) { $salt[$i] = [byte]($i * 7 + 3) }
$cred = [ArcFlow.Core.Passwords.PasswordVault]::Derive('VaultPass123', $salt)
$lib = "[password]`r`n1=ArcFlowPass!`r`n`r`n[temp]`r`nlastPass=`r`n"
$sealed = [ArcFlow.Core.Passwords.PasswordVault]::Seal($lib, $cred, '__MODE__')
[IO.File]::WriteAllText('__OUT__', $sealed, (New-Object Text.UTF8Encoding($false)))
'@
    $code = $code.Replace('__CORE__', $coreSource.Replace("'", "''")).
        Replace('__MODE__', $mode).Replace('__OUT__', $outFile.Replace("'", "''"))
    [IO.File]::WriteAllText($scriptPath, $code, (New-Object Text.UTF8Encoding($false)))
    try {
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $scriptPath
        if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $outFile)) { throw '生成测试密码库失败' }
    } finally {
        Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
    }
    return [IO.File]::ReadAllText($outFile, [Text.Encoding]::UTF8)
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

function Get-WindowDebug([int]$processId) {
    $parts = @()
    foreach ($win in Get-ProcessWindows $processId) {
        try {
            $rect = $win.Current.BoundingRectangle
            $parts += ('{0}|off={1}|x={2},y={3},w={4},h={5}' -f [string]$win.Current.Name,
                $win.Current.IsOffscreen, [int]$rect.X, [int]$rect.Y, [int]$rect.Width, [int]$rect.Height)
        } catch { }
    }
    return ($parts -join ' ; ')
}

function Get-VisibleProgressWindow($proc) {
    foreach ($win in Get-ProcessWindows $proc.Id) {
        try {
            if ([string]$win.Current.Name -eq 'ArcFlow - 正在解压' -and !$win.Current.IsOffscreen) { return $win }
        } catch { }
    }
    return $null
}

function Wait-Window($proc, [string]$title, [int]$timeoutMs = 15000, [switch]$Exact) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            $name = ''
            try { $name = [string]$win.Current.Name } catch { continue }
            if (($Exact -and $name -eq $title) -or (!$Exact -and $name -like "*$title*")) { return $win }
        }
        $proc.Refresh()
        if ($proc.HasExited) { throw "进程提前退出，等待窗口「$title」失败（退出码 $($proc.ExitCode)）" }
        Start-Sleep -Milliseconds 100
    }
    throw "等待窗口超时：$title"
}

function Wait-Control($proc, [string]$title, $controlType, [string]$name, [int]$timeoutMs = 15000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            $winName = ''
            try { $winName = [string]$win.Current.Name } catch { continue }
            if ($winName -notlike "*$title*") { continue }
            $control = Get-Control $win $controlType $name
            if ($control) { return $control }
        }
        $proc.Refresh()
        if ($proc.HasExited) { throw "进程提前退出，等待控件「$name」失败（退出码 $($proc.ExitCode)）" }
        Start-Sleep -Milliseconds 100
    }
    throw "等待控件超时：$title / $name"
}

function Get-Control($root, $controlType, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-Texts($root) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $list = @()
    try {
        foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
            $list += [string]$e.Current.Name
        }
    } catch { }
    return $list
}

function Save-Window($window, [string]$name) {
    if (!$Evidence) { return }
    Start-Sleep -Milliseconds 100
    $rect = $window.Current.BoundingRectangle
    $image = New-Object Drawing.Bitmap ([int]$rect.Width), ([int]$rect.Height)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, $image.Size)
        $image.Save((Join-Path $Evidence "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
        (Get-Texts $window) -join ' | ' | Out-File (Join-Path $Evidence "$name.txt") -Encoding utf8
    } finally { $graphics.Dispose(); $image.Dispose() }
}

function Submit-Password($dialog, [string]$password) {
    $edit = Get-Control $dialog ([System.Windows.Automation.ControlType]::Edit) '密码'
    if (!$edit) { throw '找不到密码输入框' }
    $value = $null
    if (!$edit.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        throw '密码输入框不支持 ValuePattern'
    }
    $value.SetValue($password)
    $ok = Get-Control $dialog ([System.Windows.Automation.ControlType]::Button) '确定'
    if (!$ok -or !$ok.Current.IsEnabled) { throw '确定按钮不可用' }
    $ok.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Click-Button($root, [string]$name) {
    $button = Get-Control $root ([System.Windows.Automation.ControlType]::Button) $name
    if (!$button) { throw "找不到按钮：$name" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Click-Button-Real($root, [string]$name) {
    $button = Get-Control $root ([System.Windows.Automation.ControlType]::Button) $name
    if (!$button) { throw "找不到按钮：$name" }
    $rect = $button.Current.BoundingRectangle
    [void][ArcFlowTestNative]::SetCursorPos([int]($rect.Left + $rect.Width / 2), [int]($rect.Top + $rect.Height / 2))
    Start-Sleep -Milliseconds 120
    [ArcFlowTestNative]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 70
    [ArcFlowTestNative]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
}

function Get-AutomationById($root, [string]$id) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-StationRows($root) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    $rows = @()
    try {
        foreach ($e in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
            $id = ''
            try { $id = [string]$e.GetCurrentPropertyValue([System.Windows.Automation.AutomationElement]::AutomationIdProperty) } catch { }
            if ($id -ne 'CurrentStation' -and $id -notlike 'Station*') { continue }
            try {
                $rect = $e.Current.BoundingRectangle
                if ($rect.Width -gt 0 -and $rect.Height -gt 0) { $rows += [math]::Round($rect.Top) }
            } catch { }
        }
    } catch { }
    return @($rows | Select-Object -Unique)
}

function Get-SummaryText($window) {
    $nameCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '结果摘要')
    $box = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nameCond)
    if (!$box) {
        $editCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
        foreach ($cand in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $editCond)) {
            $value = $null
            try {
                if ($cand.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value) -and
                    ([string]$value.Current.Value) -like '*最终结果：*') { $box = $cand; break }
            } catch { }
        }
    }
    if (!$box) {
        $names = @()
        foreach ($ct in @([System.Windows.Automation.ControlType]::Edit, [System.Windows.Automation.ControlType]::Text)) {
            $cond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ct)
            try {
                foreach ($e in $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
                    try { $names += (([string]$ct.ProgrammaticName) + '=' + ([string]$e.Current.Name)) } catch { }
                }
            } catch { }
        }
        throw ('找不到结果摘要控件；窗口=' + [string]$window.Current.Name + '；控件=' + ($names -join '|'))
    }
    $value = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) { return $value.Current.Value }
    $text = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$text)) { return $text.DocumentRange.GetText(-1) }
    $legacy = $null
    if ($box.TryGetCurrentPattern([System.Windows.Automation.LegacyIAccessiblePattern]::Pattern, [ref]$legacy)) { return $legacy.Current.Value }
    throw '无法读取结果摘要'
}

function Start-Interactive($app, [string]$arguments) {
    $proc = Start-Process -FilePath (Join-Path $app 'ArcFlow.exe') -ArgumentList $arguments -WorkingDirectory $app -PassThru
    $script:started.Add($proc)
    return $proc
}

function Wait-Exit($proc, [int]$timeoutMs = 15000) {
    if (!$proc.WaitForExit($timeoutMs)) {
        try { $proc.Kill() } catch { }
        throw '进程未在预期时间内退出'
    }
    $proc.Refresh()
    return $proc.ExitCode
}

function Run-Silent($app, [string]$arguments, [int]$timeoutMs = 20000) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $app 'ArcFlow.exe'
    $psi.Arguments = $arguments
    $psi.WorkingDirectory = $app
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = New-Object Text.UTF8Encoding($false)
    $psi.StandardErrorEncoding = New-Object Text.UTF8Encoding($false)
    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    [void]$proc.Start()
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if (!$proc.WaitForExit($timeoutMs)) {
        try { $proc.Kill() } catch { }
        throw "静默调用超时（疑似弹出界面）：$arguments"
    }
    [void]$proc.WaitForExit()
    return [pscustomobject]@{ Exit = $proc.ExitCode; Out = $outTask.Result; Err = $errTask.Result }
}

function Get-ExplorerWindows {
    $list = @()
    try {
        $shell = New-Object -ComObject Shell.Application
        foreach ($w in @($shell.Windows())) {
            $p = ''
            try { if ($w.Document -and $w.Document.Folder) { $p = [string]$w.Document.Folder.Self.Path } } catch { }
            if (!$p) { try { $p = [Uri]::UnescapeDataString(([Uri]$w.LocationURL).LocalPath) } catch { } }
            if ($p -match '^[A-Za-z]:') {
                $norm = $p.TrimEnd('\')
                try { $full = [IO.Path]::GetFullPath($norm) } catch { $full = $norm }
                $list += [pscustomobject]@{ Window = $w; Path = $norm; Full = $full }
            }
        }
    } catch { }
    return $list
}

function Wait-ExplorerPath([string]$path, [int]$timeoutMs = 8000) {
    $target = [IO.Path]::GetFullPath($path).TrimEnd('\')
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($item in Get-ExplorerWindows) {
            if ([string]::Equals($item.Full, $target, [StringComparison]::OrdinalIgnoreCase)) { return $item }
        }
        Start-Sleep -Milliseconds 150
    }
    return $null
}

function Send-Escape($window) {
    $hwnd = [IntPtr]$window.Current.NativeWindowHandle
    [void][ArcFlowTestNative]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 150
    [void][ArcFlowTestNative]::PostMessage($hwnd, 0x0100, [IntPtr]0x1B, [IntPtr]0)
    [void][ArcFlowTestNative]::PostMessage($hwnd, 0x0101, [IntPtr]0x1B, [IntPtr]0)
}

function Get-RegValue([string]$subKey, [string]$valueName) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($subKey.Replace('Software\Classes', $testClasses))
    if (!$key) { return $null }
    try { return $key.GetValue($valueName) } finally { $key.Close() }
}

function Get-RegCommand([string]$subKey) { return Get-RegValue $subKey '' }

try {
    foreach ($key in 'LOCALAPPDATA', 'APPDATA', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY', 'ARCFLOW_DISABLE_CLIPBOARD') {
        $oldEnv[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    [Environment]::SetEnvironmentVariable('LOCALAPPDATA', (New-Item -ItemType Directory -Path (Join-Path $tmp 'local')).FullName)
    [Environment]::SetEnvironmentVariable('APPDATA', (New-Item -ItemType Directory -Path (Join-Path $tmp 'roaming')).FullName)
    [Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_LEGACY_DISCOVERY', '1')
    [Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_CLIPBOARD', '1')

    if ($Evidence) {
        $app = New-App 'repeat' "appearance=dark`r`n" 10 1
        $archive = Join-Path $app 'repeat.zip'
        Copy-Item $sampleZip $archive
        $argsLine = '--shell x "' + $archive + '"'
        $first = Start-Interactive $app $argsLine
        $firstResult = Wait-Window $first 'ArcFlow - 解压结果通知'
        $old = Join-Path $app 'a.txt'
        $new = Join-Path $app 'a_1.txt'
        [IO.File]::WriteAllText($old, 'preserve-me')
        $proc = Start-Interactive $app $argsLine
        $busy = Wait-Window $proc 'ArcFlow - 已有解压任务'
        Save-Window $busy 'repeat-busy'
        Click-Button-Real $busy '查看当前窗口'
        Check 'Repeat shows existing result without starting a second extraction' ((Wait-Exit $proc) -ne 0 -and !$first.HasExited -and !(Test-Path $new))
        Check 'Original result is foreground' ([ArcFlowTestNative]::GetForegroundWindow().ToInt64() -eq $firstResult.Current.NativeWindowHandle)
        $proc = Start-Interactive $app $argsLine
        Click-Button (Wait-Window $proc 'ArcFlow - 已有解压任务') '继续解压'
        $confirm = Wait-Window $proc 'ArcFlow - 确认再次解压'
        Save-Window $confirm 'repeat-existing'
        Click-Button $confirm '取消'
        Click-Button (Wait-Window $proc 'ArcFlow - 解压结果通知') '确定'
        Check 'Cancel preserves existing output' ((Wait-Exit $proc) -ne 0 -and [IO.File]::ReadAllText($old) -eq 'preserve-me' -and !(Test-Path $new))
        Click-Button $firstResult '确定'
        [void](Wait-Exit $first)
        $proc = Start-Interactive $app $argsLine
        Click-Button (Wait-Window $proc 'ArcFlow - 确认再次解压') '继续解压'
        $result = Wait-Window $proc 'ArcFlow - 解压结果通知'
        Save-Window $result 'repeat-numbered'
        Click-Button $result '确定'
        Check 'Continue numbers new output' ((Wait-Exit $proc) -eq 0 -and [IO.File]::ReadAllText($old) -eq 'preserve-me' -and (Test-Path $new))
        $silent = Run-Silent $app ('x --notify=off "' + $archive + '"')
        Check 'Silent conflict numbers automatically' ($silent.Exit -eq 0 -and (Test-Path (Join-Path $app 'a_2.txt')))
        $ini = Join-Path $app 'ArcFlow.ini'
        [IO.File]::WriteAllText($ini, [IO.File]::ReadAllText($ini).Replace('language=zh-CN','language=en').Replace('appearance=dark','appearance=light'))
        $proc = Start-Interactive $app ('x "' + $archive + '"')
        $confirm = Wait-Window $proc 'ArcFlow - Extract again?' -Exact
        Save-Window $confirm 'en-existing'
        Send-Escape $confirm
        Click-Button (Wait-Window $proc 'ArcFlow - Extraction result') 'OK'
        Check 'English conflict Esc cancels' ((Wait-Exit $proc) -ne 0 -and !(Test-Path (Join-Path $app 'a_3.txt')))
        $resultPath = Join-Path $app 'conflict-result.json'
        $silent = Run-Silent $app ('x --notify=on --open-folder=off "--result=' + $resultPath + '" "' + $archive + '"')
        $resultJson = if (Test-Path -LiteralPath $resultPath) { [IO.File]::ReadAllText($resultPath, [Text.Encoding]::UTF8) } else { '' }
        Check 'Result conflict numbers automatically without prompt' ($silent.Exit -eq 0 -and
            (Test-Path (Join-Path $app 'a_3.txt')) -and $resultJson -match '"status":"ok"')

        $app = New-App 'real-transfer' "appearance=light`r`nnesting=1`r`n" 0 1
        $source = Join-Path $tmp 'synthetic.bin'
        $file = [IO.File]::Create($source)
        try { $file.SetLength(2GB) } finally { $file.Dispose() }
        $inner = Join-Path $tmp 'inner.7z'
        & $Engine a -mx1 -mmt1 $inner $source | Out-Null
        if ($LASTEXITCODE) { throw 'Inner fixture creation failed' }
        Remove-Item $source
        $outer = Join-Path $app 'outer.7z'
        & $Engine a -mx0 -v128k $outer $inner | Out-Null
        if ($LASTEXITCODE) { throw 'Outer fixture creation failed' }
        $proc = Start-Interactive $app ('x "' + $outer + '.001"')
        $progress = Wait-Window $proc 'ArcFlow - 正在解压'
        $condition = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CurrentStation')
        $deadline = [DateTime]::UtcNow.AddSeconds(90)
        $targets = @(8,45,82)
        $last = -1
        $shots = 0
        while ([DateTime]::UtcNow -lt $deadline -and $shots -lt $targets.Count) {
            $text = (Get-Texts $progress) -join '|'
            if ($text -match '第 2 层' -and $text -match '(\d+)%\s+·') {
                $value = [int]$Matches[1]
                if ($value -lt $last) { throw "Progress regressed: $last -> $value" }
                $last = $value
                if ($value -ge $targets[$shots] -and $value -lt 100) {
                    $station = $progress.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                    Check "Live 7-Zip extraction $value%" ($station.Current.Name -eq '7-Zip 解压' -and $text -match 'GB') $text
                    Save-Window $progress "transfer-$shots"
                    $shots++
                }
            }
            Start-Sleep -Milliseconds 35
        }
        Check 'Three live progress samples from nested split archive' ($shots -eq 3)
        $result = Wait-Window $proc 'ArcFlow - 解压结果通知' 60000
        Save-Window $result 'transfer-result'
        Click-Button $result '确定'
        Check 'Nested split extraction completes' ((Wait-Exit $proc) -eq 0 -and (Get-Item (Join-Path $app 'synthetic.bin')).Length -eq 2GB)
        $app = New-App 'cancel-transfer' "appearance=dark`r`n" 0 1
        $archive = Join-Path $app 'cancel.7z'
        Copy-Item $inner $archive
        $proc = Start-Interactive $app ('x "' + $archive + '"')
        $progress = Wait-Window $proc 'ArcFlow - 正在解压'
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ([DateTime]::UtcNow -lt $deadline -and ((Get-Texts $progress) -join '|') -notmatch '[1-9]\d?%\s+·') {
            Start-Sleep -Milliseconds 40
        }
        Start-Sleep -Milliseconds 420
        $product = Get-AutomationById $progress 'ConveyorProduct'
        $station = Get-AutomationById $progress 'CurrentStation'
        $stationRows = Get-StationRows $progress
        $windowHeight = $progress.Current.BoundingRectangle.Height
        $p1 = $product.Current.BoundingRectangle
        $s1 = $station.Current.BoundingRectangle
        Save-Window $progress 'dark-transfer-a'
        $p2 = $p1
        for ($sample = 0; $sample -lt 5; $sample++) {
            Start-Sleep -Milliseconds 180
            $product = Get-AutomationById $progress 'ConveyorProduct'
            $p2 = $product.Current.BoundingRectangle
            if ($p1.Left -ne $p2.Left -or $p1.Top -ne $p2.Top) { break }
        }
        Save-Window $progress 'dark-transfer-b'
        $conveyorInfo = "h=$windowHeight rows=$($stationRows -join ',')"
        Check 'Factory conveyor exposes winding lanes and moving product' ($null -ne $product -and $windowHeight -ge 400 -and $stationRows.Count -ge 2) $conveyorInfo
        $pcx = $p1.Left + $p1.Width / 2
        $scx = $s1.Left + $s1.Width / 2
        Check 'Product rides the conveyor to the current 7-Zip station' ([math]::Abs($pcx - $scx) -lt 36 -and
            [math]::Abs(($p1.Top + $p1.Height / 2) - ($s1.Top + $s1.Height / 2)) -lt 60) ("product=$p1 station=$s1")
        Check 'Conveyor product animates between phases' ($p1.Left -ne $p2.Left -or $p1.Top -ne $p2.Top) ("p1=$p1 p2=$p2")
        Save-Window $progress 'dark-transfer'
        Send-Escape $progress
        $result = Wait-Window $proc 'ArcFlow - 解压结果通知'
        Check 'Esc during 7-Zip reports cancellation' ((Get-SummaryText $result) -match '已取消')
        Click-Button $result '确定'
        Check 'Cancelled 7-Zip publishes nothing' ((Wait-Exit $proc) -ne 0 -and !(Test-Path (Join-Path $app 'synthetic.bin')))
    }

    # A. Encrypted archive: wrong library candidates -> manual prompt (wrong then correct) -> success summary.
    $appA = New-App 'app-a' "appearance=light`r`n[password]`r`n1=wrong-one`r`n2=wrong-two`r`n" 0 1
    $arcA = Join-Path $appA '加密 测试.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcA
    $proc = Start-Interactive $appA ('x "' + $arcA + '"')
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码'
    $progress = Wait-Window $proc 'ArcFlow - 正在解压'
    Check 'A interactive progress window visible' (!$progress.Current.IsOffscreen) (Get-WindowDebug $proc.Id)
    if ($Evidence -and [Windows.Forms.Screen]::PrimaryScreen.WorkingArea.Height -ge 960) {
        $ownerBounds = $progress.Current.BoundingRectangle
        $promptBounds = $dialog.Current.BoundingRectangle
        Check 'A password prompt leaves live station visible' ($promptBounds.Top -ge $ownerBounds.Bottom -or $promptBounds.Bottom -le $ownerBounds.Top) (Get-WindowDebug $proc.Id)
    }
    Save-Window $progress 'light-waiting'
    Save-Window $dialog 'light-password'
    Submit-Password $dialog 'bad-manual'
    $retry = Wait-Window $proc 'ArcFlow - 请输入压缩包密码'
    $errorText = (Get-Texts $retry) -join '|'
    Check 'A wrong manual password re-prompts with error' ($errorText -match '密码不正确')
    Save-Window $retry 'light-retry'
    Submit-Password $retry 'ArcFlowPass!'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'A success summary lists outputs' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Save-Window $resultWindow 'light-success'
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'A interactive extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appA 'a.txt')))

    # B. Cancel manual password -> explainable failure summary, non-zero exit, no output.
    # P1-4 persisted the successful password as lastPass in case A.
    Write-Ini $appA
    Remove-Item -LiteralPath (Join-Path $appA 'a.txt') -Force -ErrorAction SilentlyContinue
    $proc = Start-Interactive $appA ('x "' + $arcA + '"')
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码'
    Click-Button $dialog '取消'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'B cancel password summary explains reason' ($summary -match '最终结果：失败' -and $summary -match '已取消输入密码')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'B cancelled extraction exits failed without output' ($exit -eq 1 -and !(Test-Path -LiteralPath (Join-Path $appA 'a.txt')))

    # C. Progress window with password candidates shows progress and can be cancelled.
    $pwdIni = "`r`n[password]`r`n"
    for ($i = 1; $i -le 1200; $i++) { $pwdIni += "$i=wrong-candidate-$i`r`n" }
    $appC = New-App 'app-c' ("appearance=dark`r`n" + $pwdIni) 0 1
    $arcC = Join-Path $appC 'slow 加密.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcC
    $proc = Start-Interactive $appC ('x "' + $arcC + '"')
    $progress = Wait-Window $proc 'ArcFlow - 正在解压'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $sawTry = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $texts = Get-Texts $progress
        if (($texts -join '|') -match '正在尝试密码库') { $sawTry = $true; break }
        Start-Sleep -Milliseconds 100
    }
    Check 'C progress window reports candidate attempts' $sawTry
    Check 'C live belt shows probing, completed and upcoming stations' (($texts -contains '密码探测') -and ($texts -contains '执行中') -and ($texts -contains '✓') -and ($texts -contains '删除规则 / 清理空目录')) ($texts -join '|')
    Save-Window $progress 'dark-probing'
    Click-Button $progress '取消'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'C cancelled progress summary reports cancellation' ($summary -match '最终结果：已取消' -or $summary -match '已取消')
    Save-Window $resultWindow 'dark-cancelled'
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'C cancelled extraction exits non-zero' ($exit -eq 1 -and !(Test-Path -LiteralPath (Join-Path $appC 'a.txt')))

    # C2. Esc cancels the progress window while candidate attempts are running.
    $proc = Start-Interactive $appC ('x "' + $arcC + '"')
    $progress = Wait-Window $proc 'ArcFlow - 正在解压'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (((Get-Texts $progress) -join '|') -match '正在尝试密码库') { break }
        Start-Sleep -Milliseconds 100
    }
    Send-Escape $progress
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 15000
    $summary = Get-SummaryText $resultWindow
    Check 'C Esc cancels and reports cancellation' ($summary -match '已取消')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'C Esc cancellation exits non-zero' ($exit -eq 1 -and !(Test-Path -LiteralPath (Join-Path $appC 'a.txt')))

    # D. Silent contracts stay headless: --notify=off, --result (even with --notify=on).
    $r = Run-Silent $appA ('x --notify=off --open-folder=off "' + $arcA + '"')
    Check 'D notify=off remains silent and fails' ($r.Exit -eq 1 -and $r.Out -match '"status":"failed"' -and !(Test-Path -LiteralPath (Join-Path $appA 'a.txt')))
    $r = Run-Silent $appA ('x --notify=off "' + $arcA + '"')
    Check 'D notify=off alone remains silent and fails' ($r.Exit -eq 1 -and $r.Out -match '"status":"failed"')
    $resJson = Join-Path $tmp 'silent-result.json'
    $r = Run-Silent $appA ('x --notify=on --open-folder=off "--result=' + $resJson + '" "' + $arcA + '"')
    $resText = if (Test-Path -LiteralPath $resJson) { [IO.File]::ReadAllText($resJson, [Text.Encoding]::UTF8) } else { '' }
    Check 'D result stays silent with notify on' ($r.Exit -eq 1 -and $resText -match '"status":"failed"' -and $r.Out.Trim() -eq $resText.Trim())
    $appD = New-App 'app-d' '' 0 1
    $plain = Join-Path $appD 'plain.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $plain
    $r = Run-Silent $appD ('x --notify=off --open-folder=off "' + $plain + '"')
    Check 'D notify=off open-folder=off extracts silently' ($r.Exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appD 'a.txt')))

    # E. Protected password vault: interactive unlock (wrong then correct), silent locked failure, restart reuse.
    $vaultAsk = New-SealedVault 'ask' (Join-Path $tmp 'vault-ask.txt')
    $appE = New-App 'app-e' ("`r`n" + $vaultAsk) 0 1
    $arcE = Join-Path $appE 'vault 测试.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcE
    $proc = Start-Interactive $appE ('x "' + $arcE + '"')
    $unlock = Wait-Window $proc 'ArcFlow - 解锁密码库'
    Save-Window $unlock 'vault'
    Submit-Password $unlock 'wrong-unlock'
    $badUnlock = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            $name = ''
            try { $name = [string]$win.Current.Name } catch { continue }
            if ($name -notlike '*ArcFlow - 解锁密码库*') { continue }
            if (((Get-Texts $win) -join '|') -match '解锁密码不正确') { $unlock = $win; $badUnlock = $true; break }
        }
        if ($badUnlock) { break }
        Start-Sleep -Milliseconds 100
    }
    Check 'E wrong vault unlock re-prompts with error' $badUnlock
    Submit-Password $unlock 'VaultPass123'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'E vault unlock allows extraction' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'E interactive vault extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appE 'a.txt')))
    Remove-Item -LiteralPath (Join-Path $appE 'a.txt') -Force -ErrorAction SilentlyContinue
    $r = Run-Silent $appE ('x --notify=off --open-folder=off "' + $arcE + '"')
    Check 'E silent locked vault fails with documented reason' ($r.Exit -eq 1 -and $r.Out -match '密码库已锁定，无可用密码')

    # E2. Cancelling the vault unlock dialog falls back to the manual archive password prompt.
    $appV = New-App 'app-vault-cancel' ("`r`n" + $vaultAsk) 10 1
    $arcV = Join-Path $appV 'vault cancel.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcV
    $proc = Start-Interactive $appV ('x "' + $arcV + '"')
    $unlock = Wait-Window $proc 'ArcFlow - 解锁密码库'
    Click-Button $unlock '取消'
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码'
    $dialogTexts = (Get-Texts $dialog) -join '|'
    Check 'E cancelled vault unlock falls back to manual password prompt' ($dialogTexts -match '密码库已锁定')
    Submit-Password $dialog 'ArcFlowPass!'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'E manual password after vault cancel extracts' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'E vault cancel fallback exits ok' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appV 'a.txt')))

    $vaultRestart = New-SealedVault 'restart' (Join-Path $tmp 'vault-restart.txt')
    $appR = New-App 'app-r' ("`r`n" + $vaultRestart) 0 1
    $arcR1 = Join-Path $appR 'remember 1.7z'
    $arcR2 = Join-Path $appR 'remember 2.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcR1
    Copy-Item -LiteralPath $secretHeader -Destination $arcR2
    $out1 = Join-Path $appR 'out1'
    New-Item -ItemType Directory -Path $out1 -Force | Out-Null
    $proc = Start-Interactive $appR ('x --output="' + $out1 + '" "' + $arcR1 + '"')
    $unlock = Wait-Window $proc 'ArcFlow - 解锁密码库'
    Submit-Password $unlock 'VaultPass123'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'E restart mode unlock succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $out1 'a.txt')))
    $out2 = Join-Path $appR 'out2'
    New-Item -ItemType Directory -Path $out2 -Force | Out-Null
    $r = Run-Silent $appR ('x --notify=off --open-folder=off --output="' + $out2 + '" "' + $arcR2 + '"')
    Check 'E remembered vault credential reused by silent process' ($r.Exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $out2 'a.txt')))

    # F. resultNotify and failure visibility.
    $appF = New-App 'app-f' '' 10 0
    $plainF = Join-Path $appF 'plain.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $plainF
    $proc = Start-Interactive $appF ('x "' + $plainF + '"')
    $exit = Wait-Exit $proc 20000
    Check 'F resultNotify=0 success exits without summary' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appF 'a.txt')))
    $bad = Join-Path $appF 'not-an-archive.zip'
    Set-Content -LiteralPath $bad -Value 'hello not an archive' -Encoding ASCII
    $proc = Start-Interactive $appF ('x "' + $bad + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'F resultNotify=0 still shows failure summary' ($summary -match '最终结果：失败' -and $summary -match '失败原因')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'F invalid archive exits failed' ($exit -eq 1)

    $appF2 = New-App 'app-f2' '' 10 1
    $broken = Join-Path $appF2 'broken.7z.001'
    Copy-Item -LiteralPath $splitFirst -Destination $broken
    $proc = Start-Interactive $appF2 ('x "' + $broken + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    Save-Window $resultWindow 'failure'
    $summary = Get-SummaryText $resultWindow
    Check 'F missing volume failure summary is visible' ($summary -match '最终结果：失败' -and $summary -match '分卷')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'F missing volume exits failed' ($exit -eq 1)

    $appF3 = New-App 'app-f3' '' 10 0
    $goodDir = New-Item -ItemType Directory -Path (Join-Path $appF3 'good') -Force
    $badDir = New-Item -ItemType Directory -Path (Join-Path $appF3 'bad') -Force
    $goodZip = Join-Path $goodDir 'good.zip'
    $badZip = Join-Path $badDir 'bad.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $goodZip
    Set-Content -LiteralPath $badZip -Value 'hello not an archive' -Encoding ASCII
    $proc = Start-Interactive $appF3 ('x "' + $goodZip + '" "' + $badZip + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    $summary = Get-SummaryText $resultWindow
    Check 'F resultNotify=0 partial batch still shows failure summary' ($summary -match '最终结果：部分成功' -and $summary -match '失败原因')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'F partial batch exits failed while keeping the good output' ($exit -eq 1 -and (Test-Path -LiteralPath (Join-Path $goodDir 'a.txt')))

    # M. Multiple inputs in one interactive invocation still list every task and extract both.
    $appM = New-App 'app-multi' '' 10 1
    $dir1 = New-Item -ItemType Directory -Path (Join-Path $appM 'd1') -Force
    $dir2 = New-Item -ItemType Directory -Path (Join-Path $appM 'd2') -Force
    $m1 = Join-Path $dir1 'one.zip'
    $m2 = Join-Path $dir2 'two.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $m1
    Copy-Item -LiteralPath $sampleZip -Destination $m2
    $proc = Start-Interactive $appM ('x "' + $m1 + '" "' + $m2 + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    $summary = Get-SummaryText $resultWindow
    Check 'M multi-input summary lists both tasks' ($summary -match '最终结果：成功' -and $summary -match 'one\.zip' -and $summary -match 'two\.zip')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'M multi-input extracts both archives' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $dir1 'a.txt')) -and (Test-Path -LiteralPath (Join-Path $dir2 'a.txt')))

    # O. openFolderAfter opens the target folder only when enabled.
    $appO = New-App 'app-open' '' 10 1 1
    $plainO = Join-Path $appO 'plain.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $plainO
    $outO = New-Item -ItemType Directory -Path (Join-Path $appO 'opened-target') -Force
    $proc = Start-Interactive $appO ('x --output="' + $outO.FullName + '" "' + $plainO + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    $opened = Wait-ExplorerPath $outO.FullName 10000
    Check 'O openFolderAfter=1 opens target folder' ($opened -ne $null)
    $summary = Get-SummaryText $resultWindow
    Check 'O success summary still shown with open folder' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'O open-folder extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $outO.FullName 'a.txt')))
    if ($opened) { try { $opened.Window.Quit() } catch { }; Start-Sleep -Milliseconds 300 }

    $appN = New-App 'app-noopen' '' 10 1 0
    $plainN = Join-Path $appN 'plain.zip'
    Copy-Item -LiteralPath $sampleZip -Destination $plainN
    $outN = New-Item -ItemType Directory -Path (Join-Path $appN 'closed-target') -Force
    $proc = Start-Interactive $appN ('x --output="' + $outN.FullName + '" "' + $plainN + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    Start-Sleep -Milliseconds 1500
    Check 'O openFolderAfter=0 keeps target folder closed' ((Wait-ExplorerPath $outN.FullName 500) -eq $null)
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'O open-folder disabled extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $outN.FullName 'a.txt')))

    # G. hideRunSize threshold controls the progress window while password/summary still work.
    $appG = New-App 'app-small' "`r`n[password]`r`n1=wrong-one`r`n2=wrong-two`r`n" 10 1
    $arcG = Join-Path $appG 'small 加密.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcG
    $proc = Start-Interactive $appG ('x "' + $arcG + '"')
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码'
    $visibleProgress = Get-VisibleProgressWindow $proc
    Check 'G hideRunSize hides progress below threshold' ($visibleProgress -eq $null) (Get-WindowDebug $proc.Id)
    Submit-Password $dialog 'ArcFlowPass!'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知'
    $summary = Get-SummaryText $resultWindow
    Check 'G small archive still shows summary' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'G small archive extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appG 'a.txt')))

    $appBig = New-App 'app-big' '' 10 1
    $arcBig = Join-Path $appBig 'big 加密.7z'
    Copy-Item -LiteralPath $bigSecret -Destination $arcBig
    $proc = Start-Interactive $appBig ('x "' + $arcBig + '"')
    $progress = Wait-Window $proc 'ArcFlow - 正在解压' 15000
    Check 'G hideRunSize shows progress at/above threshold' (!$progress.Current.IsOffscreen) (Get-WindowDebug $proc.Id)
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码' 15000
    Check 'G progress remains while password prompt waits' (!$progress.Current.IsOffscreen)
    Submit-Password $dialog 'ArcFlowPass!'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 30000
    $summary = Get-SummaryText $resultWindow
    Check 'G large encrypted archive succeeds' ($summary -match '最终结果：成功' -and $summary -match 'big\.bin')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc 30000
    Check 'G large archive output exists' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appBig 'big.bin')))

    # P. External passFiles password sources in the interactive right-click flow.
    $pass28 = Join-Path $tmp 'external-28.txt'
    $sb28 = New-Object System.Text.StringBuilder
    for ($i = 1; $i -le 27; $i++) { [void]$sb28.Append(('WrongCandidate{0:D2}' -f $i)).Append("`r`n") }
    [void]$sb28.Append("ArcFlowPass!`r`n")
    [IO.File]::WriteAllText($pass28, $sb28.ToString(), (New-Object Text.UTF8Encoding($false)))
    $appP28 = New-App 'app-p28' ("`r`n[passFiles]`r`n1=$pass28`r`n") 0 1
    $iniP28 = Join-Path $appP28 'ArcFlow.ini'
    $cfgP28 = New-Object -TypeName ArcFlow.Core.Config.ConfigSnapshot -ArgumentList $iniP28, $appP28, ([IO.File]::ReadAllText($iniP28, [Text.Encoding]::UTF8))
    $sessionP28 = [ArcFlow.Core.Passwords.PasswordSession]::Create($cfgP28, '', $null)
    Check 'P external 28-line passFiles yields 28 candidates' ($sessionP28.CandidateCount -eq 28 -and ($sessionP28.Candidates -contains 'ArcFlowPass!')) ('count=' + $sessionP28.CandidateCount)
    $arcP28 = Join-Path $appP28 '外部 28 密码.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcP28
    $proc = Start-Interactive $appP28 ('x "' + $arcP28 + '"')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    $saw28 = $false
    $sawPrompt = $false
    $summaryWin = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            $winName = ''
            try { $winName = [string]$win.Current.Name } catch { continue }
            if ($winName -like '*输入压缩包密码*' -or $winName -like '*解锁密码库*') { $sawPrompt = $true }
            if ($winName -like '*ArcFlow - 解压结果通知*') { $summaryWin = $win }
            if ($winName -eq 'ArcFlow - 正在解压') {
                if (((Get-Texts $win) -join '|') -match '第\s*\d+\s*/\s*28\s*条') { $saw28 = $true }
            }
        }
        if ($summaryWin) { break }
        $proc.Refresh()
        if ($proc.HasExited) { break }
        Start-Sleep -Milliseconds 30
    }
    if (!$summaryWin) { $summaryWin = Wait-Window $proc 'ArcFlow - 解压结果通知' 10000 }
    $summary = Get-SummaryText $summaryWin
    Check 'P external passFiles progress reports 28 candidates' ($saw28 -and !$sawPrompt)
    Check 'P external passFiles correct password auto-extracts without prompt' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt' -and !$sawPrompt)
    Click-Button $summaryWin '确定'
    $exit = Wait-Exit $proc
    Check 'P external passFiles extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appP28 'a.txt')))

    $passWrong = Join-Path $tmp 'external-wrong.txt'
    $passWrong2 = Join-Path $tmp 'external-wrong2.txt'
    $passGood1 = Join-Path $tmp 'external-good1.txt'
    [IO.File]::WriteAllText($passWrong, "WrongExternalOne`r`nWrongExternalTwo`r`n", (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($passWrong2, "WrongExternalThree`r`n", (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($passGood1, "ArcFlowPass!`r`n", (New-Object Text.UTF8Encoding($false)))
    $appPExtra = New-App 'app-ptra' ("`r`n[passFiles]`r`n1=$passWrong`r`n2=$passWrong2`r`n3=$passGood1`r`n") 10 1
    $arcPExtra = Join-Path $appPExtra '外部 多文件.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcPExtra
    $proc = Start-Interactive $appPExtra ('x "' + $arcPExtra + '"')
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    $summary = Get-SummaryText $resultWindow
    Check 'P external primary+multiple extra passFiles auto-extracts' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'P external extra passFiles extraction succeeds' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appPExtra 'a.txt')))

    $appPBad = New-App 'app-pbad' ("`r`n[passFiles]`r`n1=$passWrong`r`n2=$passWrong2`r`n") 10 1
    $arcPBad = Join-Path $appPBad '外部 失败候选.7z'
    Copy-Item -LiteralPath $secretHeader -Destination $arcPBad
    $proc = Start-Interactive $appPBad ('x "' + $arcPBad + '"')
    $dialog = Wait-Window $proc 'ArcFlow - 输入压缩包密码' 20000
    $dialogTexts = (Get-Texts $dialog) -join '|'
    Check 'P external candidates all wrong then manual prompt' ($dialogTexts -match '都不正确' -or $dialogTexts -match '密码库')
    Submit-Password $dialog 'ArcFlowPass!'
    $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
    $summary = Get-SummaryText $resultWindow
    Check 'P manual password after external candidates fails extracts' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
    Click-Button $resultWindow '确定'
    $exit = Wait-Exit $proc
    Check 'P manual password after external candidates exits ok' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appPBad 'a.txt')))

    # R. Right-click menu registration keeps labels/selection and the new command runs interactively.
    $appMenu = New-App 'app-menu' '' 10 1
    $labels = [string[]]@('用 7-Zip 打开', '智能解压', '创建压缩包', '手动指定代码页解压', '打开 ArcFlow 设置',
        '解压前预览', '检查压缩包', '解压到…', '解压到当前位置')
    $selected = [bool[]]@($false, $true, $false, $false, $true, $true, $false, $false, $false)
    $testClasses = 'Software\ArcFlowTest-' + [guid]::NewGuid().ToString('N')
    try {
        $menuMessage = [ArcFlow.Core.Shell.ShellMenuService]::RegisterContext($appMenu, $labels, $selected, $testClasses)
        $unzipCommand = Get-RegCommand 'Software\Classes\*\shell\ArcFlow\shell\UnZip\command'
        $expectedUnzip = '"' + (Join-Path $appMenu 'ArcFlow.exe') + '" --shell x "%1"'
        Check 'R right-click UnZip command is interactive' ($unzipCommand -eq $expectedUnzip) ('actual=[' + $unzipCommand + ']')
        Check 'R right-click Preview uses selection' ((Get-RegCommand 'Software\Classes\*\shell\ArcFlow\shell\Preview\command') -eq
            ('"' + (Join-Path $appMenu 'ArcFlow.exe') + '" --shell preview "%1"'))
        Check 'R right-click Panel command unchanged' ((Get-RegCommand 'Software\Classes\*\shell\ArcFlow\shell\Panel\command') -eq
            ('"' + (Join-Path $appMenu 'ArcFlow.Settings.exe') + '" --standalone'))
        Check 'R custom menu labels preserved' ((Get-RegValue 'Software\Classes\*\shell\ArcFlow\shell\UnZip' 'MUIVerb') -eq '智能解压' -and
            (Get-RegValue 'Software\Classes\*\shell\ArcFlow\shell\Panel' 'MUIVerb') -eq '打开 ArcFlow 设置')
        $state = [ArcFlow.Core.Shell.ShellMenuService]::ReadContextState($testClasses)
        Check 'R menu selection state preserved' ($state.Length -eq 9 -and $state[1] -and $state[4] -and $state[5] -and
            (-not $state[0]) -and (-not $state[2]) -and (-not $state[3]) -and (-not $state[6]) -and (-not $state[7]) -and (-not $state[8]))
        Check 'R folder menu keeps only selected entries' ((Get-RegCommand 'Software\Classes\Directory\shell\ArcFlow\shell\UnZip\command') -eq $null -and
            (Get-RegCommand 'Software\Classes\Directory\shell\ArcFlow\shell\Panel\command') -eq
            ('"' + (Join-Path $appMenu 'ArcFlow.Settings.exe') + '" --standalone'))

        $plainMenu = Join-Path $appMenu 'right click.zip'
        Copy-Item -LiteralPath $sampleZip -Destination $plainMenu
        $match = [regex]::Match($unzipCommand, '^"([^"]+)"\s+(.+)$')
        $argLine = $match.Groups[2].Value.Replace('"%1"', '"' + $plainMenu + '"')
        $proc = Start-Process -FilePath $match.Groups[1].Value -ArgumentList $argLine -WorkingDirectory $appMenu -PassThru
        $script:started.Add($proc)
        $resultWindow = Wait-Window $proc 'ArcFlow - 解压结果通知' 20000
        $summary = Get-SummaryText $resultWindow
        Check 'R right-click command shows interactive summary' ($summary -match '最终结果：成功' -and $summary -match 'a\.txt')
        Click-Button $resultWindow '确定'
        $exit = Wait-Exit $proc
        Check 'R right-click command extracts successfully' ($exit -eq 0 -and (Test-Path -LiteralPath (Join-Path $appMenu 'a.txt')))
    } finally {
        [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree($testClasses, $false)
    }

    if ($Evidence) {
        # A real, multi-file encrypted archive keeps extraction and copy visible without delaying the engine.
        $motionPass = Join-Path $tmp 'motion-candidates.txt'
        [IO.File]::WriteAllLines($motionPass, [string[]](@(1..160 | ForEach-Object { "Fixture-$_" }) + 'ArcFlowPass!'))
        $app = New-App 'motion' ("appearance=light`r`n[passFiles]`r`n1=$motionPass`r`n") 0 1
        $ini = Join-Path $app 'ArcFlow.ini'
        [IO.File]::WriteAllText($ini, [IO.File]::ReadAllText($ini).Replace('language=zh-CN','language=en'))
        $files = New-Item -ItemType Directory -Path (Join-Path $tmp 'documents')
        $bytes = New-Object byte[] 4096
        for ($i = 1; $i -le 1600; $i++) { [IO.File]::WriteAllBytes((Join-Path $files.FullName "$i.bin"), $bytes) }
        $archive = Join-Path $app 'Documents.7z'
        & $Engine a -mx0 -mhe '-pArcFlowPass!' $archive $files.FullName | Out-Null
        if ($LASTEXITCODE) { throw 'Motion fixture creation failed' }
        $copy = Join-Path $tmp 'copies'
        $proc = Start-Interactive $app ('x "--copy-to=' + $copy + '" "' + $archive + '"')
        $progress = Wait-Window $proc 'ArcFlow - Extracting'
        $condition = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'CurrentStation')
        $seen = @()
        $probeStationRect = $null
        $extractStationRect = $null
        $productSeen = $null
        $conveyorRows = @()
        $deadline = [DateTime]::UtcNow.AddSeconds(90)
        while ([DateTime]::UtcNow -lt $deadline) {
            try {
                $station = $progress.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
                if (!$station) { Start-Sleep -Milliseconds 25; continue }
                $title = $station.Current.Name
            } catch [System.Windows.Automation.ElementNotAvailableException] { break }
            if ($title -notin $seen -and ($title -ne '7-Zip extraction' -or 'Password probing' -in $seen)) {
                $seen += $title
                Write-Output "Station $($seen.Count): $title"
                if ($title -in 'Password probing','7-Zip extraction','Copy to destination') {
                    Start-Sleep -Milliseconds 170
                    Save-Window $progress ('en-' + ($title -replace ' ','-'))
                    $probe = Get-Control $progress ([System.Windows.Automation.ControlType]::Text) 'Password probing'
                    if ($probe -and $title -eq 'Password probing') {
                        $center = $probe.Current.BoundingRectangle.Left
                        $probeStationRect = $probe.Current.BoundingRectangle
                        $productSeen = Get-AutomationById $progress 'ConveyorProduct'
                        $conveyorRows = Get-StationRows $progress
                    }
                    if ($probe -and $title -eq '7-Zip extraction') {
                        $left = $probe.Current.BoundingRectangle.Left
                        $extractStation = Get-AutomationById $progress 'CurrentStation'
                        if ($extractStation) { $extractStationRect = $extractStation.Current.BoundingRectangle }
                    }
                }
            }
            if ($title -eq 'Copy to destination') { break }
            Start-Sleep -Milliseconds 25
        }
        $resultWindow = Wait-Window $proc 'ArcFlow - Extraction result' 60000
        Save-Window $resultWindow 'en-result'
        Click-Button $resultWindow 'OK'
        $exit = Wait-Exit $proc
        Check 'Conveyor advances through English probing, extraction and copy' (($seen -join '|') -match 'Password probing.*7-Zip extraction.*Copy to destination') ($seen -join '|')
        Write-Output "Password probing station: x=$center -> x=$left"
        $conveyorDetail = "rows=$($conveyorRows -join ',') probe=$probeStationRect extract=$extractStationRect"
        Check 'Conveyor lays out winding station rows and moves product with the current station' ($null -ne $productSeen -and $conveyorRows.Count -ge 2 -and $null -ne $probeStationRect -and $null -ne $extractStationRect -and ($probeStationRect.Left -ne $extractStationRect.Left -or $probeStationRect.Top -ne $extractStationRect.Top)) $conveyorDetail
        Check 'Conveyor copy finishes' ($exit -eq 0 -and @(Get-ChildItem $copy -File -Recurse).Count -eq 1600)
    }
    Write-Output ("ITEM514 UI SMOKE PASS assertions=$passes")
}
finally {
    foreach ($proc in $started) {
        try { if ($proc -and !$proc.HasExited) { $proc.Kill() } } catch { }
    }
    foreach ($key in $oldEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $oldEnv[$key]) }
    if (!$KeepTemp -and (Split-Path -Parent $tmp) -eq $baseTemp -and (Split-Path -Leaf $tmp) -like 'af-item514-*' -and !((Get-Item -LiteralPath $tmp -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    } elseif ($KeepTemp) { Write-Output "TEMP=$tmp" }
}
