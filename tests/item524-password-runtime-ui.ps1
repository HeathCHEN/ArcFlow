# item 524 password runtime UI: external main password file is writable again,
# extra password files merge into the list, adding a password writes back to the
# external file, and enabling protection confirms migration then encrypts/clears
# the external file list. Runs against isolated temp apps on the test VM.
param(
    [string]$Artifacts = '',
    [switch]$KeepTemp
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ArcFlowPwdUiNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extraInfo);
}
"@
if (!$Artifacts) { $Artifacts = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts' }
$Artifacts = (Resolve-Path -LiteralPath $Artifacts).Path
$settingsSource = Join-Path $Artifacts 'ArcFlow.Settings.exe'
$coreSource = Join-Path $Artifacts 'ArcFlow.Core.dll'
$exeSource = Join-Path $Artifacts 'ArcFlow.exe'
foreach ($required in @($settingsSource, $coreSource, $exeSource)) {
    if (!(Test-Path -LiteralPath $required -PathType Leaf)) { throw ('缺少文件：' + $required) }
}
$baseTemp = [IO.Path]::GetTempPath().TrimEnd('\')
$tmp = Join-Path $baseTemp ('af-item524-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$oldEnv = @{}
$procs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
$passes = 0

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output "PASS $name"
}

function Find-Control($root, $controlType, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-AllControls($root, $controlType) {
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-List($win) {
    return Find-Control $win ([System.Windows.Automation.ControlType]::List) '已保存的密码'
}

function Wait-PasswordList($session, [int]$expectedCount, [string]$value) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        $list = Get-List $session.Window
        $count = Find-Control $session.Window ([System.Windows.Automation.ControlType]::Text) ("{0} 条密码" -f $expectedCount)
        $item = Find-Control $session.Window ([System.Windows.Automation.ControlType]::Text) $value
        if ($list -and $count -and $item) { return $list }
        Start-Sleep -Milliseconds 150
    }
    throw ('等待密码列表超时：' + $expectedCount + ' / ' + $value)
}

function Wait-Text($session, [string]$text) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Find-Control $session.Window ([System.Windows.Automation.ControlType]::Text) $text) { return $true }
        Start-Sleep -Milliseconds 150
    }
    return $false
}

function Invoke-Button($root, [string]$name) {
    $button = Find-Control $root ([System.Windows.Automation.ControlType]::Button) $name
    if (!$button) { throw ('找不到按钮：' + $name) }
    if (!$button.Current.IsEnabled) { throw ('按钮不可用：' + $name) }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Click-Point([int]$x, [int]$y) {
    [void][ArcFlowPwdUiNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 150
    [ArcFlowPwdUiNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 70
    [ArcFlowPwdUiNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 300
}

function Wait-Dialog([int]$procId, [string]$name, [int]$timeoutSec = 10) {
    $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSec)
    while ([DateTime]::UtcNow -lt $deadline) {
        $owner = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $procId)
        $roots = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children, $owner)
        $winCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Window)
        $candidates = New-Object System.Collections.ArrayList
        foreach ($win in $roots) {
            [void]$candidates.Add($win)
            try {
                foreach ($child in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $winCond)) {
                    [void]$candidates.Add($child)
                }
            } catch { }
        }
        foreach ($win in $candidates) {
            try {
                $winName = [string]$win.Current.Name
                if ($winName -eq $name -or $winName -like "*$name*") { return $win }
            } catch { }
        }
        Start-Sleep -Milliseconds 150
    }
    throw ('等待对话框超时：' + $name)
}

function Set-TextValue($element, [string]$text) {
    $value = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
        try { $value.SetValue($text); return $true } catch { }
    }
    return $false
}

function Set-PasswordField($dialog, [string]$name, [string]$text) {
    $edit = Find-Control $dialog ([System.Windows.Automation.ControlType]::Edit) $name
    if (!$edit) {
        $all = Find-AllControls $dialog ([System.Windows.Automation.ControlType]::Edit)
        if ($all.Count -eq 0) { throw ('找不到密码输入框：' + $name) }
        $edit = $all.Item(0)
    }
    if (Set-TextValue $edit $text) { return }
    $edit.SetFocus()
    Start-Sleep -Milliseconds 120
    [System.Windows.Forms.SendKeys]::SendWait($text)
    Start-Sleep -Milliseconds 120
}

function Start-Settings([string]$app) {
    $proc = Start-Process -FilePath (Join-Path $app 'ArcFlow.Settings.exe') -ArgumentList '--standalone' -WorkingDirectory $app -PassThru
    $script:procs.Add($proc)
    for ($i = 0; $i -lt 80; $i++) {
        Start-Sleep -Milliseconds 250
        $proc.Refresh()
        if ($proc.HasExited) { throw ('设置窗口提前退出，退出码 ' + $proc.ExitCode) }
        if ($proc.MainWindowHandle -ne 0) { break }
    }
    if ($proc.MainWindowHandle -eq 0) { throw '未找到设置窗口' }
    $hwnd = [IntPtr]$proc.MainWindowHandle
    $win = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    [void][ArcFlowPwdUiNative]::ShowWindow($hwnd, 9)
    [void][ArcFlowPwdUiNative]::MoveWindow($hwnd, 80, 30, 1200, 800, $true)
    [void][ArcFlowPwdUiNative]::SetWindowPos($hwnd, [IntPtr](-1), 80, 30, 1200, 800, 0x0040)
    [void][ArcFlowPwdUiNative]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 500
    $nav = Find-Control $win ([System.Windows.Automation.ControlType]::Button) '密码库'
    if (!$nav) { throw '找不到「密码库」导航按钮' }
    $nav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return [pscustomobject]@{ Proc = $proc; Hwnd = $hwnd; Window = $win }
}

function Close-Settings($session) {
    try {
        $session.Proc.Refresh()
        if (!$session.Proc.HasExited) {
            [void]$session.Proc.CloseMainWindow()
            if (!$session.Proc.WaitForExit(4000)) { try { $session.Proc.Kill() } catch { } }
        }
    } catch { }
}

function Close-LeftoverTestWindows {
    try {
        $shell = New-Object -ComObject Shell.Application
        foreach ($w in @($shell.Windows())) {
            try {
                $path = ''
                if ($w.Document -and $w.Document.Folder) { $path = [string]$w.Document.Folder.Self.Path }
                if ($path -like '*af-item524*') { $w.Quit() }
            } catch { }
        }
    } catch { }
}

try {
    foreach ($key in 'LOCALAPPDATA', 'APPDATA', 'TEMP', 'TMP', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY') {
        $oldEnv[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    [Environment]::SetEnvironmentVariable('LOCALAPPDATA', (New-Item -ItemType Directory -Path (Join-Path $tmp 'local')).FullName)
    [Environment]::SetEnvironmentVariable('APPDATA', (New-Item -ItemType Directory -Path (Join-Path $tmp 'roaming')).FullName)
    $isolatedTemp = New-Item -ItemType Directory -Path (Join-Path $tmp 'temp')
    [Environment]::SetEnvironmentVariable('TEMP', $isolatedTemp.FullName)
    [Environment]::SetEnvironmentVariable('TMP', $isolatedTemp.FullName)
    [Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_LEGACY_DISCOVERY', '1')
    Close-LeftoverTestWindows

    $app = Join-Path $tmp 'app-external'
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    Copy-Item -LiteralPath $exeSource, $coreSource, $settingsSource -Destination $app
    $primary = Join-Path $tmp 'external-passwords.txt'
    $extra = Join-Path $tmp 'extra-passwords.txt'
    $lines = New-Object System.Collections.Generic.List[string]
    for ($i = 1; $i -le 10; $i++) { $lines.Add(('SynthPass{0:D2}' -f $i)) }
    $primaryText = ($lines -join "`r`n") + "`r`n"
    [IO.File]::WriteAllText($primary, $primaryText, (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($extra, "SynthExtra`r`nSynthPass03`r`n", (New-Object Text.UTF8Encoding($false)))
    $ini = "[set]`r`nzipDir=$Artifacts`r`npassProbeEnabled=1`r`ncompactSettings=1`r`n"
    $ini += "watchEnabled=0`r`nresultNotify=0`r`nopenFolderAfter=0`r`ndynamicPassSort=1`r`nautoAddPass=0`r`n"
    $ini += "[passFiles]`r`n1=$primary`r`n2=$extra`r`n"
    $iniPath = Join-Path $app 'ArcFlow.ini'
    [IO.File]::WriteAllText($iniPath, $ini, (New-Object Text.UTF8Encoding($false)))

    $session = Start-Settings $app
    $list = Wait-PasswordList $session 11 'SynthExtra'
    Check 'external primary plus extra file merged in list' ($list -ne $null)
    $primaryAfterOpen = [IO.File]::ReadAllText($primary, [Text.Encoding]::UTF8)
    Check 'opening settings merges extra file into external primary' ($primaryAfterOpen.Contains('SynthExtra'))
    Check 'external list controls are writable' (
        $list.Current.IsEnabled -and
        (Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '新增密码').Current.IsEnabled -and
        (Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '导入密码').Current.IsEnabled -and
        (Find-Control $session.Window ([System.Windows.Automation.ControlType]::CheckBox) '密码库保护').Current.IsEnabled -and
        (Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '导出密码').Current.IsEnabled)

    # Add a password through the dialog; external file + metadata update.
    Invoke-Button $session.Window '新增密码'
    $addDialog = Wait-Dialog $session.Proc.Id '新增密码'
    $passInput = Find-Control $addDialog ([System.Windows.Automation.ControlType]::Edit) '密码'
    Check 'add password dialog has password field' ($passInput -ne $null)
    if (!(Set-TextValue $passInput 'UiAddedPass')) { throw '新增密码输入框不支持 ValuePattern' }
    Invoke-Button $addDialog '保存'
    $list = Wait-PasswordList $session 12 'UiAddedPass'
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ([IO.File]::ReadAllText($primary, [Text.Encoding]::UTF8).Contains('UiAddedPass')) { break }
        Start-Sleep -Milliseconds 150
    }
    Check 'external writable add updates main file' ([IO.File]::ReadAllText($primary, [Text.Encoding]::UTF8).Contains('UiAddedPass'))
    Check 'external add writes metadata section' ([IO.File]::ReadAllText($iniPath, [Text.Encoding]::UTF8).Contains('[passwordMeta]'))

    # Enable protection: confirm migration, clear external list, encrypt internal vault.
    $protect = Find-Control $session.Window ([System.Windows.Automation.ControlType]::CheckBox) '密码库保护'
    if (!$protect) { throw '找不到密码库保护开关' }
    $pr = $protect.Current.BoundingRectangle
    [void][ArcFlowPwdUiNative]::SetForegroundWindow($session.Hwnd)
    Click-Point ([int]($pr.X + $pr.Width / 2)) ([int]($pr.Y + $pr.Height / 2))
    $confirm = Wait-Dialog $session.Proc.Id '开启密码库保护'
    $confirmText = $confirm.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty,
            '当前使用外部密码/字典文件（明文保存）。开启密码库保护后会将密码迁入内置加密密码库，并清空「密码 / 字典文件」列表；外部文件本身不会被删除。是否继续？')))
    Check 'protection migration confirmation shown' ($confirmText -ne $null)
    Invoke-Button $confirm '迁移并开启'
    $prompt = Wait-Dialog $session.Proc.Id '开启密码库保护'
    $unlockBox = Find-Control $prompt ([System.Windows.Automation.ControlType]::Edit) '解锁密码'
    $confirmBox = Find-Control $prompt ([System.Windows.Automation.ControlType]::Edit) '确认解锁密码'
    Check 'protection password dialog has both fields' ($unlockBox -ne $null -and $confirmBox -ne $null)
    Set-PasswordField $prompt '解锁密码' 'VaultPass123'
    Set-PasswordField $prompt '确认解锁密码' 'VaultPass123'
    Invoke-Button $prompt '开启保护'
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    $sealed = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $text = [IO.File]::ReadAllText($iniPath, [Text.Encoding]::UTF8)
        if ($text.Contains('[passwordVault]')) { $sealed = $true; break }
        Start-Sleep -Milliseconds 200
    }
    $iniAfter = [IO.File]::ReadAllText($iniPath, [Text.Encoding]::UTF8)
    Check 'protection migration encrypts vault' ($sealed -and $iniAfter.Contains('mode=ask') -and !$iniAfter.Contains('UiAddedPass'))
    Check 'protection migration clears external file list' (
        ([regex]::IsMatch($iniAfter, '(?ms)^\[passFiles\]\s*\r?\n1=\s*\r?$')) -and
        !$iniAfter.Contains($extra))
    Check 'external files remain after migration' ((Test-Path $primary) -and (Test-Path $extra) -and
        [IO.File]::ReadAllText($primary, [Text.Encoding]::UTF8).Contains('UiAddedPass'))
    Close-Settings $session
    Write-Output ("ITEM524 PASSWORD RUNTIME UI PASS assertions=$passes")
}
finally {
    foreach ($proc in $procs) {
        try { if ($proc -and !$proc.HasExited) { $proc.Kill() } } catch { }
    }
    foreach ($key in $oldEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $oldEnv[$key]) }
    if (!$KeepTemp -and (Split-Path -Parent $tmp) -eq $baseTemp -and (Split-Path -Leaf $tmp) -like 'af-item524-*') {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    } elseif ($KeepTemp) { Write-Output "TEMP=$tmp" }
}
