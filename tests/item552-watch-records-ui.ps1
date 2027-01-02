# Item 552 VM UI verification (SmartZipTest11 isolated payload root):
# 1. Real isolated watcher auto-extracts a synthetic encrypted single-file mp4 zip,
#    recording watch-records + a task log entry in ArcFlow.log (masked password,
#    original source path, real numbered product path, stages, no .解压中).
# 2. Settings -> Task logs -> Watch history (监听记录) page via deep link --watch-records:
#    records table, output column, search/result filter/refresh, row details/steps,
#    copy path/open output buttons, empty/filtered states, light/dark + zh/en screenshots.
# 3. Settings -> Task logs -> Tasks (任务列表) shows the watch task with pipeline/raw log,
#    masked password, outputs and options; no .解压中; search index navigates to Watch history.
param(
    [string]$Base = '',
    [string]$Out = ''
)
$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false) } catch { }
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)
if (!$Base) { $Base = Split-Path -Parent $PSScriptRoot }
if (!$Out) { $Out = Join-Path $Base 'out' }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$script:passes = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output ("PASS {0}" -f $name)
}
function Save-Text([string]$name, [string]$text) {
    [IO.File]::WriteAllText((Join-Path $Out $name), $text, (New-Object Text.UTF8Encoding($false)))
}

$bin = Join-Path $Base 'bin'
$engineDir = Join-Path $Base 'engine'
$z7 = Join-Path $engineDir '7z.exe'
if (!(Test-Path -LiteralPath (Join-Path $bin 'ArcFlow.exe'))) { throw "missing bin\ArcFlow.exe under $Base" }
if (!(Test-Path -LiteralPath $z7)) { throw "missing engine\7z.exe under $Base" }
$app = Join-Path $Base 'app'
if (Test-Path -LiteralPath $app) { Remove-Item -LiteralPath $app -Recurse -Force }
New-Item -ItemType Directory -Force -Path $app | Out-Null
foreach ($f in 'ArcFlow.exe', 'ArcFlow.Settings.exe', 'ArcFlow.Core.dll') {
    Copy-Item -LiteralPath (Join-Path $bin $f) -Destination (Join-Path $app $f) -Force
}
try { Add-Type -Path (Join-Path $app 'ArcFlow.Core.dll') } catch { }
$local = Join-Path $Base 'local'
$roaming = Join-Path $Base 'roaming'
$temp = Join-Path $Base 'temp'
foreach ($d in $local, $roaming, $temp) {
    if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}
foreach ($k in 'LOCALAPPDATA', 'APPDATA', 'TEMP', 'TMP', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY', 'ARCFLOW_DISABLE_CLIPBOARD') {
    [Environment]::SetEnvironmentVariable($k, '', 'Process')
}
$env:LOCALAPPDATA = $local
$env:APPDATA = $roaming
$env:TEMP = $temp
$env:TMP = $temp
$env:ARCFLOW_DISABLE_LEGACY_DISCOVERY = '1'
$env:ARCFLOW_DISABLE_CLIPBOARD = '1'
$dataDir = Join-Path $local 'ArcFlow'
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
$utf8 = New-Object Text.UTF8Encoding($false)

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class Item552Native {
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr context, uint flags);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
}
'@

$uia = [Windows.Automation.AutomationElement]
$types = [Windows.Automation.TreeScope]
$valuePattern = [Windows.Automation.ValuePattern]::Pattern
$invokePattern = [Windows.Automation.InvokePattern]::Pattern
$selectionPattern = [Windows.Automation.SelectionItemPattern]::Pattern
$togglePattern = [Windows.Automation.TogglePattern]::Pattern
function Find-Element($root, [string]$name, $controlType = $null) {
    if (!$root -or [string]::IsNullOrEmpty($name)) { return $null }
    $cond = [Windows.Automation.PropertyCondition]::new($uia::NameProperty, $name)
    if ($controlType) {
        $typeCond = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, $controlType)
        $cond = [Windows.Automation.AndCondition]::new($cond, $typeCond)
    }
    try { return $root.FindFirst($types::Descendants, $cond) }
    catch [Windows.Automation.ElementNotAvailableException] { return $null }
}
function Wait-Ui([scriptblock]$probe, [string]$message, [int]$seconds = 15) {
    $until = (Get-Date).AddSeconds($seconds)
    do {
        try {
            $result = & $probe
            if ($result) { return $result }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 150
    } while ((Get-Date) -lt $until)
    throw $message
}
function Read-ControlText($element) {
    if (!$element) { return '' }
    try {
        $vp = $null
        if ($element.TryGetCurrentPattern($valuePattern, [ref]$vp)) { return [string]$vp.Current.Value }
    } catch { }
    try {
        $tp = $null
        if ($element.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern, [ref]$tp)) {
            return [string]$tp.DocumentRange.GetText(-1)
        }
    } catch { }
    return ''
}
function Collect-Names($root) {
    $list = New-Object System.Collections.Generic.List[string]
    try {
        foreach ($el in $root.FindAll($types::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
            try { $list.Add([string]$el.Current.Name) } catch { }
        }
    } catch { }
    return ($list -join '|')
}
function Collect-GridNamesAll($grid) {
    $all = ''
    $scroll = $null
    try { $scroll = $grid.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern) } catch { }
    if ($scroll -and $scroll.Current.VerticallyScrollable) {
        foreach ($percent in @(0, 50, 100)) {
            try { $scroll.SetScrollPercent(-1, $percent) } catch { }
            Start-Sleep -Milliseconds 120
            $all += '|' + (Collect-Names $grid)
        }
        try { $scroll.SetScrollPercent(-1, 0) } catch { }
    } else {
        $all = Collect-Names $grid
    }
    return $all
}
function Save-Screenshot($window, [string]$name) {
    Start-Sleep -Milliseconds 500
    $rect = $window.Current.BoundingRectangle
    $w = [int][Math]::Max(1, $rect.Width)
    $h = [int][Math]::Max(1, $rect.Height)
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    try { [void][Item552Native]::PrintWindow([IntPtr]$window.Current.NativeWindowHandle, $hdc, 2) }
    finally { $g.ReleaseHdc($hdc); $g.Dispose() }
    $bmp.Save((Join-Path $Out $name), [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}
function Write-AppIni([string]$language, [string]$appearance, [bool]$watchEnabled) {
    $lines = @(
        '[set]',
        ('zipDir=' + $engineDir),
        'extractToSameNameFolder=0',
        'nesting=0',
        'nestingMuilt=0',
        'embeddedAuto=1',
        'delSource=0',
        'delWhenHasPass=0',
        'delIntermediate=0',
        ('watchEnabled=' + $(if ($watchEnabled) { '1' } else { '0' })),
        'watchAuto=1',
        'watchRecursive=1',
        'watchSilent=1',
        'watchInterval=3',
        'watchStable=3',
        'watchInProgressMark=1',
        'watchNotifyEnabled=0',
        'watchNotifyStartup=0',
        'watchNotifyExtractStart=0',
        'watchNotifyExtractDone=0',
        'resultNotify=0',
        'openFolderAfter=0',
        'mojibakeFix=0',
        'winrarFallback=0',
        'bsdtarFallback=0',
        'autoUpdate=0',
        'extractPrecheck=0',
        ('appearance=' + $appearance),
        ('language=' + $language),
        ('targetDir=' + (Join-Path $Base 'watch')),
        '[password]',
        '1=WatchPass552',
        '[watchDirs]',
        ('1=' + (Join-Path $Base 'watch'))
    )
    [IO.File]::WriteAllText((Join-Path $app 'ArcFlow.ini'), (($lines -join "`r`n") + "`r`n"), $utf8)
}

# ---------- Phase 1: real isolated watcher writes watch-records + ArcFlow.log task entry ----------
$watchDir = Join-Path $Base 'watch'
$stage = Join-Path $Base 'stage'
foreach ($d in $watchDir, $stage) {
    if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $d | Out-Null
}
$oldDir = Join-Path $watchDir 'C5520'
New-Item -ItemType Directory -Force -Path $oldDir | Out-Null
[IO.File]::WriteAllText((Join-Path $oldDir 'old.txt'), 'old', $utf8)
$oldFile = Join-Path $watchDir 'C5520.mp4'
[IO.File]::WriteAllText($oldFile, 'old-video', $utf8)
[IO.File]::WriteAllText((Join-Path $stage 'C5520.mp4'), 'video-552', $utf8)
Push-Location $stage
try { & $z7 a -tzip '-pWatchPass552' '-mem=ZipCrypto' 'C5520_0103_012250.zip' 'C5520.mp4' | Out-Null; $zcode = $LASTEXITCODE }
finally { Pop-Location }
if ($zcode -ne 0) { throw "failed to build encrypted synthetic zip ($zcode)" }
$source = Join-Path $watchDir 'C5520_0103_012250.zip'
Copy-Item -LiteralPath (Join-Path $stage 'C5520_0103_012250.zip') -Destination $source -Force
Write-AppIni 'zh-CN' 'light' $true
$logPath = Join-Path $app 'ArcFlow.log'
$recordsPath = Join-Path $dataDir 'watch-records.txt'
$output = Join-Path $watchDir 'C5520_1.mp4'
$watchProc = Start-Process -FilePath (Join-Path $app 'ArcFlow.exe') -ArgumentList 'watch' -WorkingDirectory $app -PassThru -WindowStyle Hidden
try {
    $null = Wait-Ui {
        if (!(Test-Path -LiteralPath $output) -or !(Test-Path -LiteralPath $logPath) -or !(Test-Path -LiteralPath $recordsPath)) { return $false }
        $log = [IO.File]::ReadAllText($logPath, [Text.Encoding]::UTF8)
        $rec = [IO.File]::ReadAllText($recordsPath, [Text.Encoding]::UTF8)
        if ($log.Contains('监视结果:') -and $rec.Contains('C5520_0103_012250.zip') -and $rec.Contains('C5520_1.mp4')) { return $true }
        return $false
    } 'watcher did not produce expected output/record/task log in time' 60
    $logText = [IO.File]::ReadAllText($logPath, [Text.Encoding]::UTF8)
    $blocks = @()
    try { $blocks = @([ArcFlow.Core.Tasks.TaskLogWriter]::SplitBlocks($logText)) } catch { Add-Type -Path (Join-Path $app 'ArcFlow.Core.dll'); $blocks = @([ArcFlow.Core.Tasks.TaskLogWriter]::SplitBlocks($logText)) }
    $entry = $null
    if ($blocks.Count -gt 0) { $entry = [ArcFlow.Core.Tasks.TaskLog]::Parse($blocks[$blocks.Count - 1]) }
    Check 'vm watcher task log entry' (
        $entry -ne $null -and $entry.Action -eq 'x' -and $entry.Result -eq '成功' -and
        ($entry.File -eq $source) -and ($entry.Sources.Count -eq 1) -and ($entry.Sources[0] -eq $source) -and
        ($entry.Outputs -contains $output) -and $entry.PasswordUsed -and ($entry.Password -eq 'WatchPass552') -and
        ($entry.PasswordMode -eq '') -and ($entry.Passwords.Count -eq 0) -and
        ($entry.Options -contains '--notify=off') -and ($entry.Options -contains '--open-folder=off') -and
        ($entry.Stages.Count -ge 3) -and
        ($logText.IndexOf('  密码: WatchPass552', [StringComparison]::Ordinal) -ge 0) -and
        ($logText.IndexOf('.解压中', [StringComparison]::Ordinal) -lt 0) -and
        ($logText.IndexOf('准备解压', [StringComparison]::Ordinal) -ge 0) -and
        ($logText.IndexOf('读取压缩包', [StringComparison]::Ordinal) -ge 0) -and
        ($logText.IndexOf('监视结果: 已解压（加密压缩包已自动匹配密码）', [StringComparison]::Ordinal) -ge 0) -and
        ($blocks.Count -eq 1)) ("blocks=$($blocks.Count) entry=" + $(if ($entry) { "$($entry.Result)|$($entry.File)|$($entry.Options -join ',')|$($entry.PasswordUsed)|$($entry.Stages.Count)" } else { 'null' }))
    $decode = { param($s) $s.Replace('%0A', "`n").Replace('%0D', "`r").Replace('%09', "`t").Replace('%25', '%') }
    $record = $null
    foreach ($line in [IO.File]::ReadAllLines($recordsPath, [Text.Encoding]::UTF8)) {
        if (!$line.StartsWith("record`t")) { continue }
        $fields = $line.Split("`t") | ForEach-Object { & $decode $_ }
        if ($fields[2] -eq $source) { $record = $fields; break }
    }
    Check 'vm watcher record fields' (
        $record -ne $null -and $record[5] -eq '已解压' -and $record[6] -eq '加密压缩包已自动匹配密码' -and
        $record[7] -eq $output -and $record[8] -eq '静默后台') ("record=" + $(if ($record) { $record -join '|' } else { 'null' }))
    Check 'vm smart layout kept old folder/file intact' (
        (Test-Path -LiteralPath $output) -and ([IO.File]::ReadAllText($output, $utf8) -eq 'video-552') -and
        ([IO.File]::ReadAllText($oldFile, $utf8) -eq 'old-video') -and
        ([IO.File]::ReadAllText((Join-Path $oldDir 'old.txt'), $utf8) -eq 'old') -and
        !(Test-Path -LiteralPath (Join-Path $watchDir 'C5520.mp4.解压中')) -and
        (([IO.File]::ReadAllText($logPath, [Text.Encoding]::UTF8)) -notmatch 'C5520\\'))
} finally {
    try {
        $owner = [ArcFlow.Core.Watch.WatchOwnership]::CurrentOwner()
        if ($owner -and $owner.Pid -eq $watchProc.Id) { [void][ArcFlow.Core.Watch.WatchOwnership]::RequestStop($owner, $app, 5000) }
    } catch { }
    if (!$watchProc.HasExited) { try { [void]$watchProc.WaitForExit(5000) } catch { } }
    if (!$watchProc.HasExited) { try { $watchProc.Kill() } catch { } }
}

# Add synthetic watch events for multi-row/filter/search coverage (data file only).
$extra = @(
    ("record`t2027-01-03 03:00:01`t" + (Join-Path $watchDir 'locked552.zip') + "`tlocked552.zip`t" + $watchDir + "`t跳过`t密码错误或压缩包已加密`t`t静默后台"),
    ("record`t2027-01-03 03:00:02`t" + (Join-Path $watchDir 'gone552.zip') + "`tgone552.zip`t" + $watchDir + "`t失败`t磁盘空间不足`t`t静默后台")
)
[IO.File]::AppendAllText($recordsPath, (($extra -join "`r`n") + "`r`n"), $utf8)

# ---------- Phase 2: Settings UI in zh/light and en/dark ----------
function Loc([string]$zh, [string]$en) { if ($script:CurrentEn) { return $en } return $zh }
function Start-Settings([string]$arg) {
    $proc = Start-Process -FilePath (Join-Path $app 'ArcFlow.Settings.exe') -ArgumentList $arg -WorkingDirectory $app -PassThru
    $win = Wait-Ui {
        $proc.Refresh()
        if ($proc.HasExited) { throw 'settings process exited early' }
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { return [Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle) }
        return $null
    } 'settings window did not open' 25
    [void][Item552Native]::MoveWindow([IntPtr]$win.Current.NativeWindowHandle, 20, 20, 1600, 950, $true)
    Start-Sleep -Milliseconds 600
    return @{ Proc = $proc; Window = $win }
}
function Close-Settings($proc) {
    if ($proc -and !$proc.HasExited) {
        try { [void]$proc.CloseMainWindow() } catch { }
        if (!$proc.WaitForExit(3000)) { try { $proc.Kill() } catch { } }
    }
}
function Get-DataGrid($window, [string]$name) {
    return Wait-Ui { Find-Element $window $name ([Windows.Automation.ControlType]::DataGrid) } "DataGrid $name not found" 12
}
function Select-GridRow($grid, [string]$needle) {
    $scroll = $null
    try { $scroll = $grid.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern) } catch { }
    $percents = @(0, 50, 100)
    if (!$scroll -or !$scroll.Current.VerticallyScrollable) { $percents = @(0) }
    foreach ($percent in $percents) {
        if ($scroll) { try { $scroll.SetScrollPercent(-1, $percent) } catch { }; Start-Sleep -Milliseconds 120 }
        $rows = $grid.FindAll($types::Descendants,
            [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, [Windows.Automation.ControlType]::DataItem))
        foreach ($row in $rows) {
            $names = Collect-Names $row
            if ($names.Contains($needle)) {
                $row.GetCurrentPattern($selectionPattern).Select()
                Start-Sleep -Milliseconds 450
                return $true
            }
        }
    }
    return $false
}
function Select-ComboItem($window, [string]$comboName, [string]$itemName) {
    $combo = Wait-Ui { Find-Element $window $comboName ([Windows.Automation.ControlType]::ComboBox) } "ComboBox $comboName not found" 8
    $ec = $null
    try { $ec = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern); $ec.Expand() } catch { }
    Start-Sleep -Milliseconds 300
    $item = Find-Element $combo $itemName ([Windows.Automation.ControlType]::ListItem)
    if (!$item) { $item = Find-Element ([Windows.Automation.AutomationElement]::RootElement) $itemName ([Windows.Automation.ControlType]::ListItem) }
    if (!$item) { throw "ComboBox item $itemName not found" }
    $picked = $false
    try {
        $select = $null
        if ($item.TryGetCurrentPattern($selectionPattern, [ref]$select)) { $select.Select(); $picked = $true }
    } catch { }
    if (!$picked) {
        try {
            $invoke = $null
            if ($item.TryGetCurrentPattern($invokePattern, [ref]$invoke)) { $invoke.Invoke(); $picked = $true }
        } catch { }
    }
    if (!$picked) {
        $rect = $item.Current.BoundingRectangle
        [void][Item552Native]::SetCursorPos([int]($rect.X + $rect.Width / 2), [int]($rect.Y + $rect.Height / 2))
        [Item552Native]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
        [Item552Native]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    }
    if ($ec) { try { $ec.Collapse() } catch { } }
    Start-Sleep -Milliseconds 400
}
function Read-Edit($window, [string]$name) {
    $edit = Wait-Ui { Find-Element $window $name ([Windows.Automation.ControlType]::Edit) } "Edit $name not found" 10
    return Read-ControlText $edit
}

foreach ($mode in @(@('zh-CN', 'light'), @('en', 'dark'))) {
    $lang = $mode[0]
    $theme = $mode[1]
    $script:CurrentEn = ($lang -eq 'en')
    Write-AppIni $lang $theme $false
    $tag = "$lang-$theme"
    Write-Output ("--- UI case {0} ---" -f $tag)

    # Deep link directly to Watch history page (监听记录).
    $settings = Start-Settings '--watch-records'
    try {
        $win = $settings.Window
        $pageTitle = Loc '监听记录' 'Watch history'
        $null = Wait-Ui { Find-Element $win $pageTitle ([Windows.Automation.ControlType]::Text) } "page title $pageTitle not shown" 12
        $navButton = Wait-Ui { Find-Element $win $pageTitle ([Windows.Automation.ControlType]::Button) } "nav item $pageTitle not found" 8
        $navGroup = Find-Element $win (Loc '任务日志' 'Task logs') ([Windows.Automation.ControlType]::Expander)
        Check ("{0} watch history nav under Task logs" -f $tag) ([bool]$navButton -and [bool]$navGroup -and !$navButton.Current.IsOffscreen)
        $grid = Get-DataGrid $win (Loc '监视记录' 'Watch records')
        $null = Wait-Ui {
            $names = Collect-GridNamesAll $grid
            if ($names.Contains('C5520_0103_012250.zip') -and $names.Contains('C5520_1.mp4') -and
                $names.Contains('locked552.zip') -and $names.Contains('gone552.zip')) { return $true }
            return $false
        } 'records table missing watcher/synthetic rows' 15
        $gridNamesForCheck = ''
        $namesUntil = (Get-Date).AddSeconds(8)
        do {
            $gridNamesForCheck = Collect-GridNamesAll $grid
            if ($gridNamesForCheck.Contains('C5520_0103_012250.zip') -and $gridNamesForCheck.Contains('C5520_1.mp4') -and
                $gridNamesForCheck.Contains('locked552.zip') -and $gridNamesForCheck.Contains('gone552.zip')) { break }
            Start-Sleep -Milliseconds 300
        } while ((Get-Date) -lt $namesUntil)
        Check ("{0} watch history page shows record and output" -f $tag) (
            $gridNamesForCheck.Contains('C5520_0103_012250.zip') -and
            $gridNamesForCheck.Contains('C5520_1.mp4') -and
            $gridNamesForCheck.Contains('locked552.zip') -and
            $gridNamesForCheck.Contains('gone552.zip')) ("names=[" + $gridNamesForCheck.Substring(0, [Math]::Min(600, $gridNamesForCheck.Length)) + "]")
        $headersOk = $true
        foreach ($h in @((Loc '时间' 'Time'), (Loc '文件名' 'Filename'), (Loc '来源目录' 'Source folder'),
            (Loc '方式' 'Mode'), (Loc '结果' 'Result'), (Loc '原因' 'Reason'), (Loc '产物路径' 'Output path'))) {
            if (!(Find-Element $win $h ([Windows.Automation.ControlType]::Text))) { $headersOk = $false; Write-Output "missing header $h" }
        }
        Check ("{0} watch history table headers" -f $tag) $headersOk
        $refreshBtn = Wait-Ui { Find-Element $win (Loc '刷新' 'Refresh') ([Windows.Automation.ControlType]::Button) } 'refresh button missing' 8
        $filterCombo = Wait-Ui { Find-Element $win (Loc '结果筛选' 'Result filter') ([Windows.Automation.ControlType]::ComboBox) } 'result filter missing' 8
        $searchEdit = Wait-Ui { Find-Element $win (Loc '搜索监视记录' 'Search watch records') ([Windows.Automation.ControlType]::Edit) } 'search box missing' 8
        $openOutputBtn = Wait-Ui { Find-Element $win (Loc '打开产物' 'Open output') ([Windows.Automation.ControlType]::Button) } 'open output button missing' 8
        $copyPathBtn = Wait-Ui { Find-Element $win (Loc '复制路径' 'Copy path') ([Windows.Automation.ControlType]::Button) } 'copy path button missing' 8
        $null = Wait-Ui { Find-Element $win (Loc '打开所在目录' 'Open containing folder') ([Windows.Automation.ControlType]::Button) } 'open folder button missing' 8
        $null = Wait-Ui { Find-Element $win (Loc '清空记录' 'Clear records') ([Windows.Automation.ControlType]::Button) } 'clear button missing' 8
        Check ("{0} watch history controls present" -f $tag) ([bool]$refreshBtn -and [bool]$filterCombo -and [bool]$searchEdit)
        $pageScroll = Find-Element $win (Loc '监听记录设置' 'Watch history settings') ([Windows.Automation.ControlType]::Pane)
        if (!$pageScroll) { $pageScroll = Find-Element $win (Loc '监听记录设置' 'Watch history settings') $null }
        if ($pageScroll) {
            try { $pageScroll.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1, 0) } catch { }
            Start-Sleep -Milliseconds 250
        }
        Save-Screenshot $win ("{0}-watch-records.png" -f $tag)

        $selected = Wait-Ui {
            if (Select-GridRow $grid 'C5520_0103_012250.zip') { return $true }
            return $false
        } 'watcher row not selectable' 10
        Check ("{0} watcher row selectable" -f $tag) $selected
        $detail = $null
        $detailUntil = (Get-Date).AddSeconds(12)
        do {
            $null = Select-GridRow $grid 'C5520_0103_012250.zip'
            Start-Sleep -Milliseconds 350
            $detailTextNow = Read-Edit $win (Loc '记录详情' 'Record details')
            if ($detailTextNow.IndexOf($source, [StringComparison]::Ordinal) -ge 0 -and
                $detailTextNow.IndexOf($output, [StringComparison]::Ordinal) -ge 0) {
                $detail = $detailTextNow
                break
            }
            Start-Sleep -Milliseconds 250
        } while ((Get-Date) -lt $detailUntil)
        if (!$detail) { throw ("record detail did not update after selection | detail=[" + (Read-Edit $win (Loc '记录详情' 'Record details')) + "]") }
        $detailExpected = @($source, $output, (Loc '已解压' 'Extracted'), (Loc '加密压缩包已自动匹配密码' 'Encrypted archive matched password automatically'),
            (Loc '静默后台' 'Silent background'), (Loc '步骤：' 'Steps:'), (Loc '自动解压' 'Auto extraction'))
        $missingDetail = @($detailExpected | Where-Object { $detail.IndexOf($_, [StringComparison]::Ordinal) -lt 0 })
        Check ("{0} record detail, steps and product path" -f $tag) ($missingDetail.Count -eq 0) ("missing=[" + ($missingDetail -join ';') + "] detail=[" + ($detail -replace "`r?`n", ' / ') + "]")
        Check ("{0} open output/copy path enabled and copy path copies source" -f $tag) (
            $openOutputBtn.Current.IsEnabled -and $copyPathBtn.Current.IsEnabled)
        try { [Windows.Forms.Clipboard]::Clear() } catch { }
        $copyPathBtn.GetCurrentPattern($invokePattern).Invoke()
        $clipOk = $false
        try {
            $clipOk = Wait-Ui {
                $text = ''
                try { $text = [Windows.Forms.Clipboard]::GetText() } catch { }
                if ($text -eq $source) { return $true }
                return $false
            } 'clipboard did not receive source path' 5
        } catch { $clipOk = $false }
        Check ("{0} copy path button copies source path" -f $tag) ([bool]$clipOk) ("clipboard=" + $(try { [Windows.Forms.Clipboard]::GetText() } catch { '' }))
        if ($pageScroll) {
            try { $pageScroll.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1, 100) } catch { }
            Start-Sleep -Milliseconds 300
        }
        Save-Screenshot $win ("{0}-watch-records-detail.png" -f $tag)
        if ($pageScroll) {
            try { $pageScroll.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1, 0) } catch { }
            Start-Sleep -Milliseconds 200
        }

        # Search filter.
        $searchEdit.GetCurrentPattern($valuePattern).SetValue('C5520_1.mp4')
        $null = Wait-Ui { (Collect-GridNamesAll $grid).Contains('C5520_0103_012250.zip') -and !((Collect-GridNamesAll $grid).Contains('locked552.zip')) } 'search filter did not narrow rows' 8
        Check ("{0} watch history search filter" -f $tag) ((Collect-GridNamesAll $grid).Contains('C5520_0103_012250.zip') -and !((Collect-GridNamesAll $grid).Contains('locked552.zip')))
        $searchEdit.GetCurrentPattern($valuePattern).SetValue('')
        $null = Wait-Ui { (Collect-GridNamesAll $grid).Contains('locked552.zip') } 'clearing search did not restore rows' 8

        # Result filter combo.
        Select-ComboItem $win (Loc '结果筛选' 'Result filter') (Loc '失败' 'Failed')
        $null = Wait-Ui { (Collect-GridNamesAll $grid).Contains('gone552.zip') -and !((Collect-GridNamesAll $grid).Contains('C5520_0103_012250.zip')) } 'result filter did not isolate failed rows' 8
        Check ("{0} watch history result filter" -f $tag) ((Collect-GridNamesAll $grid).Contains('gone552.zip') -and !((Collect-GridNamesAll $grid).Contains('C5520_0103_012250.zip')))
        Select-ComboItem $win (Loc '结果筛选' 'Result filter') (Loc '全部结果' 'All results')
        $null = Wait-Ui { (Collect-GridNamesAll $grid).Contains('C5520_0103_012250.zip') } 'result filter did not reset' 8

        # Refresh button.
        Start-Sleep -Milliseconds 400
        $refreshNames = ''
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            $refreshBtn = Wait-Ui { Find-Element $win (Loc '刷新' 'Refresh') ([Windows.Automation.ControlType]::Button) } 'refresh button missing' 8
            $refreshBtn.GetCurrentPattern($invokePattern).Invoke()
            Start-Sleep -Milliseconds 900
            $refreshNames = Collect-GridNamesAll $grid
            if ($refreshNames.Contains('C5520_0103_012250.zip')) { break }
            Start-Sleep -Milliseconds 500
        }
        Check ("{0} watch history refresh keeps rows" -f $tag) ($refreshNames.Contains('C5520_0103_012250.zip')) (
            "names=[" + $refreshNames.Substring(0, [Math]::Min(500, $refreshNames.Length)) + "]")
    } finally {
        Close-Settings $settings.Proc
    }

    # Task list page shows the watch task (pipeline + raw log + product + masked password).
    $settings = Start-Settings '--task-list'
    try {
        $win = $settings.Window
        $null = Wait-Ui { Find-Element $win (Loc '任务列表' 'Tasks') ([Windows.Automation.ControlType]::Text) } 'task list page not shown' 12
        $tasksGrid = Get-DataGrid $win (Loc '最近任务' 'Recent tasks')
        $null = Wait-Ui { (Collect-GridNamesAll $tasksGrid).Contains('C5520_0103_012250.zip') } 'watch task missing from task list' 12
        Check ("{0} task list shows watch task row" -f $tag) ((Collect-GridNamesAll $tasksGrid).Contains('C5520_0103_012250.zip'))
        $taskSelected = Wait-Ui {
            if (Select-GridRow $tasksGrid 'C5520_0103_012250.zip') { return $true }
            return $false
        } 'watch task row not selectable' 10
        Check ("{0} watch task row selected" -f $tag) $taskSelected
        $pipeline = Wait-Ui { Find-Element $win (Loc '任务流水线' 'Task pipeline') $null } 'task pipeline view missing' 10
        $pipelineNames = Wait-Ui {
            $text = Collect-Names $pipeline
            if ($text.Contains('C5520_1.mp4') -and $text.IndexOf((Loc '成功' 'Success'), [StringComparison]::Ordinal) -ge 0) { return $text }
            return $null
        } 'watch task pipeline missing product/success' 12
        Check ("{0} task pipeline shows product, stages and 553 unprotected password" -f $tag) (
            $pipelineNames.Contains('C5520_1.mp4') -and
            $pipelineNames.IndexOf((Loc '成功' 'Success'), [StringComparison]::Ordinal) -ge 0 -and
            $pipelineNames.Contains('WatchPass552') -and
            $pipelineNames.IndexOf('***', [StringComparison]::Ordinal) -lt 0 -and
            $pipelineNames.IndexOf('.解压中', [StringComparison]::Ordinal) -lt 0 -and
            $pipelineNames.IndexOf((Loc '读取压缩包' 'Reading archive'), [StringComparison]::Ordinal) -ge 0)
            ("pipeline=[" + $pipelineNames.Substring(0, [Math]::Min(500, $pipelineNames.Length)) + "]")
        Save-Screenshot $win ("{0}-tasks.png" -f $tag)
        # Raw log tab exposes options, product, masked password and no marker/plaintext.
        $rawToggle = Wait-Ui { Find-Element $win (Loc '显示原始日志' 'Show raw log') $null } 'raw log toggle missing' 8
        try { $rawToggle.GetCurrentPattern($togglePattern).Toggle() } catch { $rawToggle.GetCurrentPattern($invokePattern).Invoke() }
        $rawText = Wait-Ui {
            $raw = Find-Element $win (Loc '任务文字详情' 'Task text details') $null
            $text = Read-ControlText $raw
            if ($text.Contains('--notify=off') -and $text.Contains('C5520_1.mp4')) { return $text }
            return $null
        } 'watch task raw log missing fields' 10
        Check ("{0} task raw log has options/product/553 password, no marker" -f $tag) (
            $rawText.Contains('--notify=off') -and $rawText.Contains('--open-folder=off') -and
            $rawText.Contains('C5520_1.mp4') -and $rawText.Contains('  密码: WatchPass552') -and
            $rawText.IndexOf('  密码: ***', [StringComparison]::Ordinal) -lt 0 -and
            $rawText.IndexOf('.解压中', [StringComparison]::Ordinal) -lt 0)
            ("raw=[" + $rawText.Substring(0, [Math]::Min(500, $rawText.Length)) + "]")
        # Settings search index navigates to Watch history page.
        $searchBox = Wait-Ui { Find-Element $win (Loc '搜索设置' 'Search settings') ([Windows.Automation.ControlType]::Edit) } 'settings search box missing' 8
        $searchBox.GetCurrentPattern($valuePattern).SetValue((Loc '监听记录' 'Watch history'))
        $searchRoot = $uia::RootElement
        $searchList = Wait-Ui { Find-Element $searchRoot (Loc '设置搜索结果' 'Settings search results') ([Windows.Automation.ControlType]::List) } 'settings search results missing' 8
        $searchItem = Wait-Ui { Find-Element $searchList (Loc '监听记录' 'Watch history') ([Windows.Automation.ControlType]::ListItem) } 'Watch history search entry missing' 8
        Check ("{0} settings search index finds Watch history" -f $tag) ([bool]$searchItem)
        $searchBox.GetCurrentPattern($valuePattern).SetValue('')
    } finally {
        Close-Settings $settings.Proc
    }
}

Save-Text 'ui-result.txt' ("PASS count=" + $script:passes)
Write-Output ("PASS all vm item552 ui checks: " + $script:passes)
