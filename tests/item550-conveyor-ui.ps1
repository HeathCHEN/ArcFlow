# Synthetic fixtures only. Run in a disposable interactive Windows VM.
param([Parameter(Mandatory)][string]$Artifacts, [Parameter(Mandatory)][string]$Evidence, [switch]$IsolatedDesktop)
if (!$IsolatedDesktop) { throw 'Requires -IsolatedDesktop' }
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class ConveyorDesktop {
 [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
 [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, [Out] ulong[] counters);
 public static ulong Written(IntPtr process) {
    ulong[] counters = new ulong[6];
    if (!GetProcessIoCounters(process, counters)) throw new InvalidOperationException();
    return counters[4];
 }
 [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
}
'@
[void][ConveyorDesktop]::SetProcessDpiAwarenessContext([IntPtr](-4))
$uia = [Windows.Automation.AutomationElement]
$desc = [Windows.Automation.TreeScope]::Descendants
$root = Join-Path ([IO.Path]::GetTempPath()) ('flow-' + [guid]::NewGuid().ToString('N').Substring(0,8))
New-Item -ItemType Directory -Force -Path $root,$Evidence | Out-Null
$engine = Join-Path $Artifacts '7z.exe'
$script:passes = 0
$script:proc = $null
function Assert-Flow($condition, $name) {
    if (!$condition) { throw "FAIL $name" }
    $script:passes++
    Write-Host "PASS $name"
}
function Wait-Flow($predicate, $seconds = 30) {
    $until = [datetime]::Now.AddSeconds($seconds)
    do {
        if (& $predicate) { return }
        if ($script:proc -and $script:proc.HasExited) { throw "Early exit $($script:proc.ExitCode) waiting for $predicate" }
        Start-Sleep -Milliseconds 45
    } while ([datetime]::Now -lt $until)
    throw "Timeout $predicate"
}
function Find-Flow($id) {
    return $script:window.FindFirst($desc, [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $id))
}
function Read-Flow {
    $items = $script:window.FindAll($desc,[Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Text))
    return ($items | ForEach-Object { $_.Current.Name }) -join '|'
}
function Invoke-Flow($item) {
    $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Save-Flow($label) {
    $rect = $script:window.Current.BoundingRectangle
    $image = New-Object Drawing.Bitmap ([int]$rect.Width),([int]$rect.Height)
    $g = [Drawing.Graphics]::FromImage($image)
    try {
        $g.CopyFromScreen([int]$rect.X,[int]$rect.Y,0,0,$image.Size)
        $image.Save("$Evidence\$label.png",[Drawing.Imaging.ImageFormat]::Png)
    } finally { $g.Dispose(); $image.Dispose() }
    Write-Host "$label $(Read-Flow)"
}
function New-FlowApp($name, $lang, $theme, $count) {
    $script:app = Join-Path $root $name
    New-Item -ItemType Directory -Path $app | Out-Null
    foreach ($file in 'ArcFlow.exe','ArcFlow.Settings.exe','ArcFlow.Core.dll') { Copy-Item "$Artifacts\$file" $app }
    $ini = @('[set]',"zipDir=$Artifacts","appearance=$theme","language=$lang",'hideRunSize=0','resultNotify=0',
        'openFolderAfter=0','watchEnabled=0','delSource=0','delAfterCopy=0','delWhenHasPass=0','delIntermediate=0',
        'winrarFallback=0','bsdtarFallback=0','nesting=1','mojibakeFix=0','passProbeEnabled=1','passProbeThreads=1',
        'previewPasswordBudgetSec=55','previewCache=0','previewAutoProbe=0','[password]')
    for ($i=1; $i -lt $count; $i++) { $ini += "$i=synthetic-$i" }
    $ini += "$count=Fixture550"
    [IO.File]::WriteAllLines("$app\ArcFlow.ini", $ini, [Text.UTF8Encoding]::new($false))
}
function Start-Flow($exe,$arguments) {
    $script:proc = Start-Process -FilePath "$app\$exe" -WorkingDirectory $app -ArgumentList $arguments -PassThru
    Wait-Flow { $script:proc.Refresh(); $script:proc.MainWindowHandle -ne 0 }
    $script:window = $uia::FromHandle($script:proc.MainWindowHandle)
    [void][ConveyorDesktop]::SetForegroundWindow($script:proc.MainWindowHandle)
    Write-Host "$($script:window.Current.Name) dpi=$([ConveyorDesktop]::GetDpiForWindow($script:proc.MainWindowHandle))"
}
function Stop-Flow {
    if ($script:proc -and !$script:proc.HasExited) {
        [void]$script:proc.CloseMainWindow()
        if (!$script:proc.WaitForExit(4000)) { $script:proc.Kill(); $script:proc.WaitForExit() }
    }
    $script:proc = $null
}
function Suspend-Flow($name) {
    Invoke-Flow (Find-Flow 'PauseResume')
    Wait-Flow { (Find-Flow 'ConveyorState').Current.Name -match '已暂停|Paused' }
    Start-Sleep -Milliseconds 250
    Save-Flow $name
    $before = (Read-Flow).Split('|') | Where-Object { $_ -match '\d+%|\d+/\d+' }
    $a = (Find-Flow 'ConveyorProduct').Current.BoundingRectangle
    $engineProcess = Get-Process -Name 7z -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $engine }
    $cpu = $engineProcess.CPU
    Start-Sleep -Milliseconds 850
    $after = (Read-Flow).Split('|') | Where-Object { $_ -match '\d+%|\d+/\d+' }
    $b = (Find-Flow 'ConveyorProduct').Current.BoundingRectangle
    Assert-Flow ($before -and (($before -join '|') -eq ($after -join '|')) -and $a.Equals($b)) "$name counters and cargo frozen"
    if ($name -eq 'nested-paused') {
        Assert-Flow ($null -ne $engineProcess) 'real 7z child remains alive'
        $engineProcess.Refresh()
        Assert-Flow (!$engineProcess.HasExited -and $engineProcess.CPU -eq $cpu) '7z CPU time stationary while paused'
    }
}
$old = @{}
try {
    foreach ($key in 'TEMP','TMP','LOCALAPPDATA','APPDATA','USERPROFILE','ARCFLOW_DISABLE_LEGACY_DISCOVERY','ARCFLOW_DISABLE_CLIPBOARD') {
        $old[$key] = [Environment]::GetEnvironmentVariable($key)
        $value = if ($key.StartsWith('ARCFLOW')) { '1' } else { [IO.Directory]::CreateDirectory("$root\$key").FullName }
        [Environment]::SetEnvironmentVariable($key,$value)
    }
    New-FlowApp 'listing' 'zh-CN' 'light' 1
    Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open("$app\many.zip",[IO.Compression.ZipArchiveMode]::Create)
    try { for ($i=0;$i -lt 24000;$i++) { [void]$zip.CreateEntry("group/item-$i.txt") } }
    finally { $zip.Dispose() }
    Start-Flow 'ArcFlow.Settings.exe' ('--preview "' + $app + '\many.zip"')
    Wait-Flow { Find-Flow 'ConveyorProduct' }
    Save-Flow 'preview-listing'
    Assert-Flow ((Find-Flow 'CurrentStation').Current.Name -eq '读取目录') 'real preview listing stage'
    Stop-Flow
    [IO.File]::WriteAllText("$root\member.txt",'synthetic preview')
    & $engine a -mhe=on -pFixture550 "$root\locked.7z" "$root\member.txt" | Out-Null
    foreach ($mode in 'hit','cancel') {
        if ($mode -eq 'hit') { New-FlowApp $mode 'zh-CN' 'light' 130 } else { New-FlowApp $mode 'en' 'dark' 160 }
        Start-Flow 'ArcFlow.Settings.exe' ('--preview "' + $root + '\locked.7z"')
        if ($mode -eq 'cancel') { $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(555,605) }
        Save-Flow "$mode-reading"
        Wait-Flow { (Find-Flow 'PreviewPasswordStatus').Current.Name -match '\d+/\d+' }
        Start-Sleep -Milliseconds 150
        Save-Flow "$mode-probing"
        $button = Find-Flow 'PreviewPause'
        Assert-Flow ((Find-Flow 'ConveyorProduct') -and $button -and $button.Current.IsEnabled) "$mode preview line and controls"
        Invoke-Flow $button
        Wait-Flow { (Read-Flow) -match '已暂停|Paused' }
        $first = (Find-Flow 'PreviewPasswordStatus').Current.Name
        Start-Sleep -Milliseconds 600
        Save-Flow "$mode-paused"
        Assert-Flow ($first -eq (Find-Flow 'PreviewPasswordStatus').Current.Name) "$mode preview paused"
        if ($mode -eq 'hit') {
            Invoke-Flow $button
            Wait-Flow { Find-Flow 'PreviewFoundPassword' }
            Start-Sleep -Milliseconds 1100
            Assert-Flow ((Read-Flow) -match '1 个文件') 'matched preview shows listing'
        } else {
            Invoke-Flow ($window.FindFirst($desc,[Windows.Automation.PropertyCondition]::new($uia::NameProperty,'Cancel attempts')))
            Wait-Flow { (Find-Flow 'PreviewPasswordStatus').Current.Name -match 'cancel' }
            Start-Sleep -Milliseconds 1000
            Assert-Flow ((Read-Flow) -match 'read-only|cancelled') 'cancel attempts while paused, keep manual retry'
        }
        Save-Flow "$mode-ready"
        Stop-Flow
    }
    New-FlowApp 'probe' 'zh-CN' 'light' 100
    Copy-Item "$root\locked.7z" $app
    Start-Flow 'ArcFlow.exe' 'x locked.7z'
    Wait-Flow { (Read-Flow) -match '\d+/\d+' }
    Suspend-Flow 'probe-paused'
    Invoke-Flow (Find-Flow 'PauseResume')
    Assert-Flow ($proc.WaitForExit(60000) -and $proc.ExitCode -eq 0 -and (Test-Path "$app\member.txt")) 'password resume extracts'
    $stream = [IO.File]::Create("$root\batch.bin")
    try { $stream.SetLength(2147483648L) } finally { $stream.Dispose() }
    & $engine a -mx1 -mmt1 "$root\inner.7z" "$root\batch.bin" | Out-Null
    New-FlowApp 'nested' 'zh-CN' 'light' 1
    & $engine a -mx0 "$app\outer.7z" "$root\inner.7z" | Out-Null
    New-Item -ItemType Directory -Path "$root\copies" | Out-Null
    Start-Flow 'ArcFlow.exe' ('x "--copy-to=' + $root + '\copies" outer.7z')
    Wait-Flow { (Read-Flow) -match '第 2 层.+[1-9]\d?%\s+·' }
    Wait-Flow { (Find-Flow 'CurrentStation').Current.Name -eq '7-Zip 解压' }
    Start-Sleep -Milliseconds 850
    Save-Flow 'nested-extract'
    Suspend-Flow 'nested-paused'
    Invoke-Flow (Find-Flow 'PauseResume')
    Wait-Flow { (Find-Flow 'ConveyorPhase').Current.Name -match '复制到目标目录' } 80
    Wait-Flow { (Read-Flow) -match '\d+%\s+·' }
    Start-Sleep -Milliseconds 1160
    Suspend-Flow 'copy-paused'
    $writes = [ConveyorDesktop]::Written($proc.Handle)
    $size1 = (Get-ChildItem "$root\copies" -Force -Recurse -File | Measure-Object Length -Sum).Sum
    Start-Sleep -Milliseconds 700
    $size2 = (Get-ChildItem "$root\copies" -Force -Recurse -File | Measure-Object Length -Sum).Sum
    Assert-Flow ($writes -gt 0 -and $writes -eq [ConveyorDesktop]::Written($proc.Handle)) "copy process stopped writing at $writes bytes"
    Assert-Flow ($size1 -eq $size2 -and $size1 -gt 0 -and $size1 -lt 2GB) "staged copy frozen $size1"
    Invoke-Flow (Find-Flow 'PauseResume')
    Assert-Flow ($proc.WaitForExit(60000) -and $proc.ExitCode -eq 0 -and (Get-ChildItem "$root\copies" -Recurse -Filter batch.bin).Length -eq 2GB) 'resumed nested copy complete'
    New-FlowApp 'abort' 'en' 'dark' 1
    Copy-Item "$root\inner.7z" $app
    Start-Flow 'ArcFlow.exe' 'x inner.7z'
    Wait-Flow { (Read-Flow) -match '[1-9]\d?%\s+·' }
    Start-Sleep -Milliseconds 900
    Save-Flow 'en-running'
    Suspend-Flow 'en-paused'
    [void][ConveyorDesktop]::SetForegroundWindow($proc.MainWindowHandle)
    [Windows.Forms.SendKeys]::SendWait('{ESC}')
    Wait-Flow { $proc.Refresh(); $proc.MainWindowTitle -match 'Extraction result' }
    $script:window = $uia::FromHandle($proc.MainWindowHandle)
    Save-Flow 'cancelled-result'
    Invoke-Flow ($window.FindFirst($desc,[Windows.Automation.PropertyCondition]::new($uia::NameProperty,'OK')))
    Assert-Flow ($proc.WaitForExit(20000) -and $proc.ExitCode -ne 0 -and !(Test-Path "$app\batch.bin")) 'Esc while paused cancels and discards staging'
    $result = "$app\result.json"
    & $engine a "$app\silent.7z" "$root\member.txt" | Out-Null
    $silent = Start-Process -FilePath "$app\ArcFlow.exe" -WorkingDirectory $app -ArgumentList ('x "--result=' + $result + '" silent.7z') -PassThru
    Assert-Flow ($silent.WaitForExit(15000) -and $silent.ExitCode -eq 0 -and (Test-Path $result) -and
        ((Get-Content $result -Raw -Encoding utf8 | ConvertFrom-Json).status -eq 'ok')) 'silent result contract'
    Write-Host "PASS count=$script:passes"
} catch {
    Write-Host $_.ScriptStackTrace
    try { Save-Flow 'failure' } catch { }
    throw
} finally {
    Stop-Flow
    Start-Sleep -Milliseconds 300
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key,$old[$key]) }
    if ((Split-Path -Leaf $root) -match '^flow-[a-f0-9]{8}$' -and (Split-Path -Parent $root) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
