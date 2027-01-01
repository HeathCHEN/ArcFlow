# item 518 UI regression: external read-only password library stays scrollable (scrollbar
# thumb drag, wheel scrolling and inner->outer page wheel handoff) while editing stays
# disabled; internal editable library keeps edit buttons enabled and scrollable.
param(
    [string]$Artifacts = '',
    [switch]$KeepTemp
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ArcFlowScrollNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extraInfo);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int w, int h, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int cmd);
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
$tmp = Join-Path $baseTemp ('af-item518-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
$oldEnv = @{}
$procs = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
$passes = 0

function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output "PASS $name"
}

function Get-Desc($el) {
    try {
        $r = $el.Current.BoundingRectangle
        $ct = [string]$el.Current.ControlType.ProgrammaticName
        if ([double]::IsInfinity($r.X) -or [double]::IsNaN($r.X)) { return ($ct + ' name=[' + $el.Current.Name + '] rect=inf') }
        return ('{0} name=[{1}] en={2} off={3} rect=({4},{5},{6},{7})' -f $ct, $el.Current.Name, $el.Current.IsEnabled,
            $el.Current.IsOffscreen, [int]$r.X, [int]$r.Y, [int]$r.Width, [int]$r.Height)
    } catch { return ('ERR:' + $_.Exception.Message) }
}

function Find-Control($root, $controlType, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Find-AllControls($root, $controlType, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    return $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-List($win) {
    return Find-Control $win ([System.Windows.Automation.ControlType]::List) '已保存的密码'
}

function Get-ListState($list) {
    $sp = $null
    if (!$list.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern, [ref]$sp)) {
        return [pscustomobject]@{ Supported = $false; Percent = -1.0; ViewSize = 0.0; Scrollable = $false }
    }
    return [pscustomobject]@{
        Supported = $true
        Percent = [double]$sp.Current.VerticalScrollPercent
        ViewSize = [double]$sp.Current.VerticalViewSize
        Scrollable = [bool]$sp.Current.VerticallyScrollable
    }
}

function Get-VisibleBars($win) {
    $out = New-Object System.Collections.ArrayList
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ScrollBar)
    foreach ($bar in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
        try {
            $r = $bar.Current.BoundingRectangle
            if ([double]::IsInfinity($r.X) -or [double]::IsNaN($r.X) -or $r.Width -le 0) { continue }
            if ($bar.Current.IsOffscreen -or !$bar.Current.IsEnabled) { continue }
            $rv = $null
            if (!$bar.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$rv)) { continue }
            [void]$out.Add([pscustomobject]@{
                Element = $bar; Rect = $r; Value = [double]$rv.Current.Value; Maximum = [double]$rv.Current.Maximum
            })
        } catch { }
    }
    return $out
}

function Get-OuterBar($win, $listRect) {
    foreach ($item in Get-VisibleBars $win) {
        if ($item.Rect.Height -gt ($listRect.Height + 50)) { return $item }
    }
    return $null
}

function Click-Point([int]$x, [int]$y) {
    [void][ArcFlowScrollNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 120
    [ArcFlowScrollNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [ArcFlowScrollNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 250
}

function Wheel([int]$x, [int]$y, [int]$delta, [int]$times) {
    [void][ArcFlowScrollNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 150
    for ($i = 0; $i -lt $times; $i++) {
        [ArcFlowScrollNative]::mouse_event(0x0800, 0, 0, $delta, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 70
    }
    Start-Sleep -Milliseconds 350
}

function Drag-Point([int]$x1, [int]$y1, [int]$x2, [int]$y2) {
    [void][ArcFlowScrollNative]::SetCursorPos($x1, $y1)
    Start-Sleep -Milliseconds 150
    [ArcFlowScrollNative]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 120
    $steps = 12
    for ($i = 1; $i -le $steps; $i++) {
        $x = [int]($x1 + ($x2 - $x1) * $i / $steps)
        $y = [int]($y1 + ($y2 - $y1) * $i / $steps)
        [void][ArcFlowScrollNative]::SetCursorPos($x, $y)
        [ArcFlowScrollNative]::mouse_event(0x0001, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 40
    }
    [ArcFlowScrollNative]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 350
}

function Close-LeftoverTestWindows {
    try {
        $shell = New-Object -ComObject Shell.Application
        foreach ($w in @($shell.Windows())) {
            try {
                $path = ''
                if ($w.Document -and $w.Document.Folder) { $path = [string]$w.Document.Folder.Self.Path }
                if ($path -like '*SmartZipTest*' -or $path -like '*af-item518*' -or $path -like '*af-probe518*') { $w.Quit() }
            } catch { }
        }
    } catch { }
}

function New-TestApp([string]$name, [string]$extraIni) {
    $app = Join-Path $tmp $name
    New-Item -ItemType Directory -Path $app -Force | Out-Null
    Copy-Item -LiteralPath $exeSource, $coreSource, $settingsSource -Destination $app
    $ini = "[set]`r`nzipDir=$Artifacts`r`npassProbeEnabled=1`r`ncompactSettings=1`r`n"
    $ini += "watchEnabled=0`r`nresultNotify=0`r`nopenFolderAfter=0`r`n" + $extraIni
    [IO.File]::WriteAllText((Join-Path $app 'ArcFlow.ini'), $ini, (New-Object Text.UTF8Encoding($false)))
    return $app
}

function Start-Settings([string]$app) {
    $proc = Start-Process -FilePath (Join-Path $app 'ArcFlow.Settings.exe') -ArgumentList '--standalone' -WorkingDirectory $app -PassThru
    $script:procs.Add($proc)
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 250
        $proc.Refresh()
        if ($proc.HasExited) { throw ('设置窗口提前退出，退出码 ' + $proc.ExitCode) }
        if ($proc.MainWindowHandle -ne 0) { break }
    }
    if ($proc.MainWindowHandle -eq 0) { throw '未找到设置窗口' }
    $hwnd = [IntPtr]$proc.MainWindowHandle
    $win = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    [void][ArcFlowScrollNative]::ShowWindow($hwnd, 9)
    [void][ArcFlowScrollNative]::MoveWindow($hwnd, 80, 30, 1200, 800, $true)
    [void][ArcFlowScrollNative]::SetWindowPos($hwnd, [IntPtr](-1), 80, 30, 1200, 800, 0x0040)
    [void][ArcFlowScrollNative]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 500
    $nav = Find-Control $win ([System.Windows.Automation.ControlType]::Button) '密码库'
    if (!$nav) { throw '找不到「密码库」导航按钮' }
    $nav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    return [pscustomobject]@{ Proc = $proc; Hwnd = $hwnd; Window = $win }
}

function Wait-PasswordList($session, [int]$expectedCount, [string]$firstValue) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        $list = Get-List $session.Window
        $count = Find-Control $session.Window ([System.Windows.Automation.ControlType]::Text) ("{0} 条密码" -f $expectedCount)
        $first = Find-Control $session.Window ([System.Windows.Automation.ControlType]::Text) $firstValue
        if ($list -and $count -and $first) { return $list }
        Start-Sleep -Milliseconds 150
    }
    throw ('等待密码列表超时：' + $firstValue)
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

    # External plain-text password file (read-only mode).
    $passFile = Join-Path $tmp 'external-passwords.txt'
    $lines = New-Object System.Collections.Generic.List[string]
    for ($i = 1; $i -le 28; $i++) { $lines.Add(('SynthPass{0:D2}' -f $i)) }
    $passText = ($lines -join "`r`n") + "`r`n"
    [IO.File]::WriteAllText($passFile, $passText, (New-Object Text.UTF8Encoding($false)))
    $app = New-TestApp 'app-external' ("`r`n[passFiles]`r`n1=$passFile`r`n")
    $session = Start-Settings $app
    $list = Wait-PasswordList $session 28 'SynthPass01'
    Check 'readonly external list shows 28 passwords' ($list -ne $null)
    $listRect = $list.Current.BoundingRectangle
    $listState = Get-ListState $list
    Check 'readonly external list is enabled and scrollable' ($list.Current.IsEnabled -and $listState.Supported -and $listState.Scrollable -and $listState.ViewSize -gt 1 -and $listState.ViewSize -lt 100) (Get-Desc $list + ' ' + $listState.Percent + '/' + $listState.ViewSize)
    $editButtons = Find-AllControls $list ([System.Windows.Automation.ControlType]::Button) '修改密码'
    $deleteButtons = Find-AllControls $list ([System.Windows.Automation.ControlType]::Button) '删除密码'
    $editDisabled = $editButtons.Count -gt 0
    foreach ($b in $editButtons) { if ($b.Current.IsEnabled) { $editDisabled = $false } }
    $deleteDisabled = $deleteButtons.Count -gt 0
    foreach ($b in $deleteButtons) { if ($b.Current.IsEnabled) { $deleteDisabled = $false } }
    Check 'readonly external row edit/delete buttons stay disabled' ($editDisabled -and $deleteDisabled)
    Check 'readonly external add/import/category buttons disabled, export enabled' (
        !(Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '新增密码').Current.IsEnabled -and
        !(Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '导入密码').Current.IsEnabled -and
        !(Find-Control $session.Window ([System.Windows.Automation.ControlType]::CheckBox) '密码库保护').Current.IsEnabled -and
        (Find-Control $session.Window ([System.Windows.Automation.ControlType]::Button) '导出密码').Current.IsEnabled)

    $outerBefore = Get-OuterBar $session.Window $listRect
    Check 'outer page has visible scrollbar' ($outerBefore -ne $null -and $outerBefore.Maximum -gt 50) ('outer=' + $(if ($outerBefore) { $outerBefore.Value.ToString('N1') + '/' + $outerBefore.Maximum.ToString('N1') } else { 'null' }))
    $outerStart = $outerBefore.Value

    # Drag the inner list scrollbar thumb from the top area downward.
    $listStart = (Get-ListState $list).Percent
    $sx = [int]($listRect.X + $listRect.Width - 6)
    Drag-Point $sx ([int]($listRect.Y + 40)) $sx ([int]($listRect.Y + 160))
    $listAfterDrag = Get-ListState $list
    Check 'readonly external list scrollbar drag changes offset' ($listAfterDrag.Percent -gt $listStart + 3)
        ('before=' + $listStart.ToString('N1') + ' after=' + $listAfterDrag.Percent.ToString('N1'))
    $outerAfterDrag = (Get-OuterBar $session.Window $listRect).Value
    Check 'list scrollbar drag leaves outer page offset unchanged' ([Math]::Abs($outerAfterDrag - $outerStart) -lt 2)
        ('outer=' + $outerAfterDrag.ToString('N1'))
    $cx = [int]($listRect.X + 300)
    $cy = [int]($listRect.Y + 100)
    Wheel $cx $cy 120 20
    Start-Sleep -Milliseconds 300
    $listTopState = Get-ListState $list
    Check 'list scroll offset reset to top for wheel test' ($listTopState.Percent -le 1)

    # Click inside the list to activate the window and wheel-scroll the list itself.
    Click-Point $cx $cy
    $fg = [ArcFlowScrollNative]::GetForegroundWindow()
    Check 'settings window is foreground for wheel input' ($fg -eq $session.Hwnd)
    # Clicking a row can make the page bring the list into view; reset the outer page
    # to the top with wheel-up over the options area before testing inner scrolling.
    Wheel ([int]($listRect.X + 300)) 250 120 40
    Start-Sleep -Milliseconds 300
    $listRect = $list.Current.BoundingRectangle
    $outerResetTop = (Get-OuterBar $session.Window $listRect).Value
    Check 'outer page reset to top before list wheel test' ($outerResetTop -le 2) ('outer=' + $outerResetTop.ToString('N1'))
    $listRect = $list.Current.BoundingRectangle
    $cx = [int]($listRect.X + 300)
    $cy = [int]($listRect.Y + 100)
    $outerBeforeWheel = (Get-OuterBar $session.Window $listRect).Value
    Wheel $cx $cy -120 4
    $listAfterWheel = Get-ListState $list
    Check 'wheel inside list scrolls the list' ($listAfterWheel.Percent -gt 5 -and $listAfterWheel.Percent -lt 95)
        ('percent=' + $listAfterWheel.Percent.ToString('N1'))
    $outerAfterListWheel = (Get-OuterBar $session.Window $listRect).Value
    Check 'wheel inside list does not move outer page before edge' ([Math]::Abs($outerAfterListWheel - $outerBeforeWheel) -lt 2)
        ('outer=' + $outerAfterListWheel.ToString('N1'))

    # Continue wheel down at the list bottom: edge handoff scrolls the outer page.
    Wheel $cx $cy -120 70
    $listBottom = Get-ListState $list
    $outerAfterBottom = (Get-OuterBar $session.Window $listRect).Value
    Check 'wheel at list bottom hands off to outer page' ($listBottom.Percent -ge 99 -and $outerAfterBottom -gt $outerBeforeWheel + 5)
        ('list=' + $listBottom.Percent.ToString('N1') + ' outer=' + $outerAfterBottom.ToString('N1'))
    $outerBottomValue = $outerAfterBottom

    # Wheel up from list bottom: first scrolls list to top, then hands off up to outer page.
    Wheel $cx $cy 120 80
    $listAfterUp = Get-ListState $list
    $outerAfterUp = (Get-OuterBar $session.Window $listRect).Value
    Check 'wheel at list top hands off upward to outer page' ($listAfterUp.Percent -le 1 -and $outerAfterUp -lt $outerBottomValue - 5)
        ('list=' + $listAfterUp.Percent.ToString('N1') + ' outer=' + $outerAfterUp.ToString('N1') + ' from=' + $outerBottomValue.ToString('N1'))

    # Outer page wheel over the options area.
    $outerBeforeOuterWheel = (Get-OuterBar $session.Window $listRect).Value
    Wheel ([int]($listRect.X + 300)) 250 -120 5
    $outerAfterOuterWheel = (Get-OuterBar $session.Window $listRect).Value
    $listDuringOuterWheel = (Get-ListState $list).Percent
    Check 'wheel over outer page options scrolls the page' ($outerAfterOuterWheel -gt $outerBeforeOuterWheel + 5 -and $listDuringOuterWheel -le 1)
        ('outer=' + $outerAfterOuterWheel.ToString('N1') + ' from=' + $outerBeforeOuterWheel.ToString('N1'))

    # Outer page scrollbar thumb drag.
    Wheel ([int]($listRect.X + 300)) 250 120 40
    Start-Sleep -Milliseconds 300
    $outerReset = Get-OuterBar $session.Window $listRect
    $outerBar = Get-OuterBar $session.Window $listRect
    $dragX = [int]($outerBar.Rect.X + $outerBar.Rect.Width / 2)
    $dragFromY = [int]($outerBar.Rect.Y + 80)
    $dragToY = [int]($outerBar.Rect.Y + 280)
    Drag-Point $dragX $dragFromY $dragX $dragToY
    $outerAfterDragBar = (Get-OuterBar $session.Window $listRect).Value
    Check 'outer page scrollbar drag changes outer offset' ($outerAfterDragBar -gt $outerReset.Value + 5)
        ('before=' + $outerReset.Value.ToString('N1') + ' after=' + $outerAfterDragBar.ToString('N1'))

    # Selected read-only rows still keep edit/delete disabled.
    $editAfter = Find-AllControls $list ([System.Windows.Automation.ControlType]::Button) '修改密码'
    $stillDisabled = $editAfter.Count -gt 0
    foreach ($b in $editAfter) { if ($b.Current.IsEnabled) { $stillDisabled = $false } }
    Check 'readonly external row actions stay disabled after interaction' $stillDisabled
    Check 'external password file content unchanged' ([IO.File]::ReadAllText($passFile, [Text.Encoding]::UTF8) -eq $passText)
    Check 'external ini keeps read-only passFiles source' ([IO.File]::ReadAllText((Join-Path $app 'ArcFlow.ini'), [Text.Encoding]::UTF8).Contains($passFile))
    Close-Settings $session
    Start-Sleep -Milliseconds 300

    # Internal editable library stays editable and scrollable.
    $inline = New-Object System.Text.StringBuilder
    foreach ($line in $lines) { [void]$inline.Append($line).Append("`r`n") }
    $inlinePasswords = "`r`n[password]`r`n"
    for ($i = 0; $i -lt $lines.Count; $i++) { $inlinePasswords += (($i + 1).ToString() + '=' + $lines[$i] + "`r`n") }
    $appInternal = New-TestApp 'app-internal' $inlinePasswords
    $sessionInternal = Start-Settings $appInternal
    $listInternal = Wait-PasswordList $sessionInternal 28 'SynthPass01'
    $listInternalRect = $listInternal.Current.BoundingRectangle
    $stateInternal = Get-ListState $listInternal
    Check 'internal editable list is enabled and scrollable' ($listInternal.Current.IsEnabled -and $stateInternal.Supported -and $stateInternal.Scrollable -and $stateInternal.ViewSize -gt 1 -and $stateInternal.ViewSize -lt 100)
    $editEnabled = Find-AllControls $listInternal ([System.Windows.Automation.ControlType]::Button) '修改密码'
    $anyEnabled = $false
    foreach ($b in $editEnabled) { if ($b.Current.IsEnabled) { $anyEnabled = $true } }
    Check 'internal editable row edit buttons stay enabled' $anyEnabled
    Check 'internal add password button enabled' (Find-Control $sessionInternal.Window ([System.Windows.Automation.ControlType]::Button) '新增密码').Current.IsEnabled
    $internalStart = (Get-ListState $listInternal).Percent
    $isx = [int]($listInternalRect.X + $listInternalRect.Width - 6)
    Drag-Point $isx ([int]($listInternalRect.Y + 40)) $isx ([int]($listInternalRect.Y + 160))
    $internalAfter = Get-ListState $listInternal
    Check 'internal editable list scrollbar drag changes offset' ($internalAfter.Percent -gt $internalStart + 3)
        ('before=' + $internalStart.ToString('N1') + ' after=' + $internalAfter.Percent.ToString('N1'))
    Close-Settings $sessionInternal

    Write-Output ("ITEM518 PASSWORD SCROLL UI PASS assertions=$passes")
}
finally {
    foreach ($proc in $procs) {
        try { if ($proc -and !$proc.HasExited) { $proc.Kill() } } catch { }
    }
    foreach ($key in $oldEnv.Keys) { [Environment]::SetEnvironmentVariable($key, $oldEnv[$key]) }
    if (!$KeepTemp -and (Split-Path -Parent $tmp) -eq $baseTemp -and (Split-Path -Leaf $tmp) -like 'af-item518-*') {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    } elseif ($KeepTemp) { Write-Output "TEMP=$tmp" }
}
