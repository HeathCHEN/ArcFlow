# Only run from the SmartZipTest11 disposable interactive harness.
param([switch]$IsolatedDesktop)
$ErrorActionPreference = 'Stop'
if (!$IsolatedDesktop -or $PSScriptRoot -ne 'C:\SmartZipTest\scripts') { throw 'Requires isolated VM harness' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class DesktopParity {
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
 [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
 [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int n);
 [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
 [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls,string caption);
}
'@
$base = 'C:\SmartZipTest'
$root = New-Item -ItemType Directory -Path "$base\bin\parity"
$env:LOCALAPPDATA = (New-Item -ItemType Directory "$root\local").FullName
$env:APPDATA = (New-Item -ItemType Directory "$root\roaming").FullName
$env:ARCFLOW_DISABLE_LEGACY_DISCOVERY = '1'
$env:ARCFLOW_DISABLE_CLIPBOARD = '1'
Copy-Item "$base\bin\ArcFlow*" $root
$exe = "$root\ArcFlow.exe"
$settings = "$root\ArcFlow.Settings.exe"
$ini = @"
[set]
zipDir=C:\SmartZipTest\7z
watchEnabled=0
watchAuto=0
autoUpdate=0
delSource=0
delIntermediate=0
delAfterCopy=0
delWhenHasPass=0
openFolderAfter=0
resultNotify=0
hideRunSize=100
compressFormat=7z
language=zh-CN
"@
[IO.File]::WriteAllText("$root\ArcFlow.ini", $ini)
$children = New-Object 'System.Collections.Generic.List[System.Diagnostics.Process]'
function Launch($binary,$line) {
    $p = Start-Process -FilePath $binary -ArgumentList $line -WorkingDirectory $root -PassThru
    $children.Add($p)
    return $p
}
function Verify($name, [scriptblock]$condition) {
    for ($i=0; $i -lt 100; $i++) {
        if (& $condition) { Write-Output "PASS $name"; return }
        Start-Sleep -Milliseconds 150
    }
    throw "FAIL $name"
}
try {
    $p = Launch $settings '--standalone'
    Verify 'settings opened' { $p.Refresh(); $p.MainWindowHandle -ne 0 }
    $hwnd = $p.MainWindowHandle
    Start-Sleep -Seconds 1
    [void][DesktopParity]::ShowWindow($hwnd,6)
    $second = Launch $exe '--task-list'
    Verify 'task deep link reused settings and restored window' {
        $p.Refresh()
        $second.HasExited -and !$p.HasExited -and ![DesktopParity]::IsIconic($hwnd) -and
            @(Get-Process ArcFlow.Settings | Where-Object Path -eq $settings).Count -eq 1
    }
    Write-Output "Settings hwnd=$hwnd active=$([DesktopParity]::GetForegroundWindow())"
    $window = [Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $refresh = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::NameProperty, '刷新列表')
    Verify 'tasks page visible' { $window.FindFirst([Windows.Automation.TreeScope]::Descendants,$refresh) }
    [void]$p.CloseMainWindow()
    Verify 'settings closed' { $p.HasExited }
    $folder = (New-Item -ItemType Directory "$root\selected").FullName
    Copy-Item "$base\fixtures\sample.zip" "$folder\a.zip"
    Copy-Item "$base\fixtures\split\num.7z.*" $folder
    $shell = New-Object -ComObject Shell.Application
    $shell.Open($folder)
    Verify 'Explorer opened synthetic directory' {
        $script:explorer = @($shell.Windows() | Where-Object { $_.Document.Folder.Self.Path -eq $folder })[0]
        $null -ne $explorer
    }
    $view = $explorer.Document
    Start-Sleep -Seconds 2
    $keys = New-Object -ComObject WScript.Shell
    $keys.SendKeys('%')
    [void][DesktopParity]::SetForegroundWindow([IntPtr]$explorer.HWND)
    foreach ($item in $view.Folder.Items()) { $view.SelectItem($item,1) }
    Write-Output "Explorer hwnd=$($explorer.HWND) active=$([DesktopParity]::GetForegroundWindow()) selected=$($view.SelectedItems().Count)"
    Verify 'Explorer multi-selection' { $view.SelectedItems().Count -gt 2 -and [DesktopParity]::GetForegroundWindow().ToInt64() -eq $explorer.HWND }
    $batch = Launch $exe "--shell x `"$folder\a.zip`""
    Verify 'shell batch completed' { $batch.HasExited -and $batch.ExitCode -eq 0 }
    $log = Get-Content "$root\ArcFlow.log" -Encoding UTF8 -Raw
    $ids = [regex]::Matches($log,'批次: ([0-9a-fA-F-]+)')
    Verify 'one normal and one deduplicated split task share batch' { $ids.Count -eq 2 -and $ids[0].Value -eq $ids[1].Value }
    Verify 'Explorer refreshed after extraction' { @($view.Folder.Items() | Where-Object Path -like '*\a*.txt').Count -gt 0 }
    $explorer.Quit()
    $explorer = $null
    $pack = Launch $exe "a --notify=off `"$folder\a.txt`""
    Verify 'compression respects configured format' { $pack.HasExited -and $pack.ExitCode -eq 0 -and (Test-Path "$folder\a.7z") }
    $check = Launch $exe "t `"$folder\a.zip`""
    Verify 'check summary despite resultNotify=0' { $check.Refresh(); $check.MainWindowTitle -like '*检查结果*' }
    [void]$check.CloseMainWindow()
    Verify 'check closed' { $check.HasExited }
    Add-Type -Path "$root\ArcFlow.Core.dll"
    $slow = "$root\slow.7z"
    Copy-Item "$base\scripts\fixtures\big-secret.7z" $slow
    $passwords = (1..1500 | ForEach-Object { "$_=not-a-match-$_" }) -join "`r`n"
    [IO.File]::WriteAllText("$root\ArcFlow.ini", "$ini`r`n[password]`r`n$passwords")
    $check = Launch $exe "t `"$slow`""
    Verify 'large archive check progress' { $check.Refresh(); $check.MainWindowTitle -like '*正在检查*' }
    $live = [ArcFlow.Core.Tasks.LiveTask]::Read($root.FullName)[0]
    [ArcFlow.Core.Tasks.LiveTask]::Control($root.FullName,$live,'pause-task')
    Verify 'check task paused' { [ArcFlow.Core.Tasks.LiveTask]::Read($root.FullName)[0].Result -eq '已暂停' }
    [ArcFlow.Core.Tasks.LiveTask]::Control($root.FullName,$live,'resume-task')
    Verify 'check task resumed' { [ArcFlow.Core.Tasks.LiveTask]::Read($root.FullName)[0].Result -eq '进行中' }
    [void][DesktopParity]::SetForegroundWindow($check.MainWindowHandle)
    $keys.SendKeys('{ESC}')
    Verify 'Escape cancels check' { $check.Refresh(); $check.MainWindowTitle -like '*已取消*' }
    [void]$check.CloseMainWindow()
    Verify 'cancel returns nonzero' { $check.HasExited -and $check.ExitCode -eq 1 }
    $tag = 'arcflow-recycle-' + [guid]::NewGuid().ToString('N')
    $src = New-Item -ItemType Directory "$root\rules"
    $restore = New-Item -ItemType Directory "$root\restored"
    [IO.File]::WriteAllText("$src\$tag.txt", 'synthetic')
    [IO.File]::WriteAllText("$src\keep.txt", 'preserve')
    & "$base\7z\7z.exe" a "$root\rules.7z" "$src\*" | Out-Null
    [IO.File]::WriteAllText("$root\ArcFlow.ini", "$ini`r`n[deleteExp]`r`n1=^$tag`r`n")
    $recycle = Launch $exe "x --notify=off `"$root\rules.7z`""
    Verify 'deleteExp completes' { $recycle.HasExited -and $recycle.ExitCode -eq 0 }
    $bin = $shell.NameSpace(10)
    Verify 'deleteExp put unique synthetic file in recycle bin' {
        $script:deleted = $bin.Items() | Where-Object { $_.Name -eq "$tag.txt" -or $_.Name -eq $tag } | Select-Object -First 1
        $null -ne $deleted
    }
    $shell.NameSpace($restore.FullName).MoveHere($deleted, 20)
    Verify 'recovered only synthetic recycle entry' { (Test-Path "$restore\$tag.txt") -and (Get-Content "$restore\$tag.txt") -eq 'synthetic' }
    $tool = "$base\bin\日文乱码处理软件.exe"
    if (Test-Path $tool) {
        [IO.File]::WriteAllText("$root\ArcFlow.ini", "$ini`r`nmojibakeFix=1`r`nmojibakeExe=$tool`r`n")
        $bad = [Text.Encoding]::GetEncoding(936).GetString([Text.Encoding]::UTF8.GetBytes('中文.txt'))
        [IO.File]::WriteAllText("$root\$bad",'synthetic')
        & "$base\7z\7z.exe" a "$root\bad.7z" "$root\$bad" | Out-Null
        $dest = New-Item -ItemType Directory "$root\bad-out"
        $moji = Launch $exe "x --output=`"$dest`" `"$root\bad.7z`""
        Verify 'mojibake confirmation visible' {
            $script:confirm = [DesktopParity]::FindWindow('#32770','ArcFlow - 乱码文件名')
            $confirm -ne 0
        }
        [void][DesktopParity]::SetForegroundWindow($confirm)
        $keys.SendKeys('n')
        Verify 'external mojibake tool window visible' {
            $script:external = Get-Process -Name '日文乱码处理软件' -ErrorAction SilentlyContinue | Where-Object Path -eq $tool | Select-Object -First 1
            $external -and $external.MainWindowHandle -ne 0
        }
        $children.Add($external)
        [void]$external.CloseMainWindow()
        Verify 'mojibake tool and extraction finished' { $external.HasExited -and $moji.HasExited }
    }
} finally {
    if ($explorer) { $explorer.Quit() }
    foreach ($child in $children) {
        if (!$child.HasExited) { Stop-Process -Id $child.Id -Force }
    }
}
