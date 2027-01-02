# P1-6 download-watch real UI verification (run on isolated VM desktop):
# prompt window Extract now / Later, prompted reprocessed after watchAuto=1,
# watchSilent=0 progress/password/vault unlock/result dialogs, watchSilent=1 silent failure hint,
# watcher ownership/run key, and independent --watch-notify host lifecycle.
param(
    [string]$Artifacts = 'C:\SmartZipTest\bin',
    [string]$Engine = 'C:\SmartZipTest\7z\7z.exe',
    [string]$Fixtures = 'C:\SmartZipTest\fixtures',
    [string]$Out = 'C:\SmartZipTest\out',
    [switch]$KeepTemp,
    [switch]$ClickNotification
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class ArcFlowWatchUiNative {
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@
if (!(Test-Path -LiteralPath $Artifacts -PathType Container)) { throw "缺少 artifacts：$Artifacts" }
if (!(Test-Path -LiteralPath $Engine -PathType Leaf)) { throw "缺少 7z.exe：$Engine" }
if (!(Test-Path -LiteralPath $Fixtures -PathType Container)) { throw "缺少夹具：$Fixtures" }
$engineDir = Split-Path -Parent $Engine
$exeSource = Join-Path $Artifacts 'ArcFlow.exe'
$coreSource = Join-Path $Artifacts 'ArcFlow.Core.dll'
if (!(Test-Path -LiteralPath $exeSource) -or !(Test-Path -LiteralPath $coreSource)) { throw '缺少 ArcFlow.exe / ArcFlow.Core.dll' }
if (-not ('ArcFlow.Core.Config.ConfigSnapshot' -as [type])) { Add-Type -Path $coreSource }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$passes = 0
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    if (!$ok) { throw "FAIL $name | $detail" }
    $script:passes++
    Write-Output "PASS $name"
}
$tmp = Join-Path ([IO.Path]::GetTempPath().TrimEnd('\')) ('af-watch-ui-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$local = Join-Path $tmp 'local'
$roaming = Join-Path $tmp 'roaming'
$temp = Join-Path $tmp 'temp'
New-Item -ItemType Directory -Force -Path $local, $roaming, $temp | Out-Null
$oldEnv = @{}
foreach ($k in 'LOCALAPPDATA', 'APPDATA', 'TEMP', 'TMP', 'ARCFLOW_DISABLE_LEGACY_DISCOVERY') {
    $oldEnv[$k] = [Environment]::GetEnvironmentVariable($k)
}
[Environment]::SetEnvironmentVariable('LOCALAPPDATA', $local)
[Environment]::SetEnvironmentVariable('APPDATA', $roaming)
[Environment]::SetEnvironmentVariable('TEMP', $temp)
[Environment]::SetEnvironmentVariable('TMP', $temp)
[Environment]::SetEnvironmentVariable('ARCFLOW_DISABLE_LEGACY_DISCOVERY', '1')
$started = New-Object System.Collections.Generic.List[System.Diagnostics.Process]
$watcherApps = New-Object System.Collections.Generic.List[string]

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
            foreach ($child in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $winCond)) { [void]$list.Add($child) }
        } catch { }
    }
    return $list
}
function Wait-Window($proc, [string]$title, [int]$timeoutMs = 20000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in Get-ProcessWindows $proc.Id) {
            try {
                $name = [string]$win.Current.Name
                if ($name -eq $title -or $name -like "*$title*") { return $win }
            } catch { }
        }
        $proc.Refresh()
        if ($proc.HasExited) { throw "进程提前退出，等待窗口「$title」失败（退出码 $($proc.ExitCode)）" }
        Start-Sleep -Milliseconds 100
    }
    throw "等待窗口超时：$title"
}
function Get-Control($root, $controlType, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, $name)))
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}
function Click-Button($root, [string]$name) {
    $button = Get-Control $root ([System.Windows.Automation.ControlType]::Button) $name
    if (!$button) { throw "找不到按钮：$name" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Submit-Password($dialog, [string]$password) {
    $edit = Get-Control $dialog ([System.Windows.Automation.ControlType]::Edit) '密码'
    if (!$edit) { throw '找不到密码输入框' }
    $value = $null
    if (!$edit.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) { throw '密码输入框不支持 ValuePattern' }
    $value.SetValue($password)
    $ok = Get-Control $dialog ([System.Windows.Automation.ControlType]::Button) '确定'
    if (!$ok) {
        $ok = Get-Control $dialog ([System.Windows.Automation.ControlType]::Button) '解锁密码'
        if (!$ok) { $ok = Get-Control $dialog ([System.Windows.Automation.ControlType]::Button) 'Unlock' }
    }
    if (!$ok -or !$ok.Current.IsEnabled) { throw '确定/解锁按钮不可用' }
    $ok.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Get-EditValue($root) {
    foreach ($attempt in 1..20) {
        foreach ($ct in @([System.Windows.Automation.ControlType]::Edit, [System.Windows.Automation.ControlType]::Document)) {
            $cond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty, $ct)
            foreach ($el in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)) {
                $value = $null
                try {
                    if ($el.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$value)) {
                        $text = [string]$value.Current.Value
                        if ($text.Length -gt 0) { return $text }
                    }
                } catch { }
                try {
                    $tp = $null
                    if ($el.TryGetCurrentPattern([System.Windows.Automation.TextPattern]::Pattern, [ref]$tp)) {
                        $text = [string]$tp.DocumentRange.GetText(-1)
                        if ($text.Length -gt 0) { return $text }
                    }
                } catch { }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    return ''
}
function Find-WindowByTitle([string]$title, [int]$timeoutMs = 1500) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
    while ([DateTime]::UtcNow -lt $deadline) {
        foreach ($win in [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children, $cond)) {
            try { if ([string]$win.Current.Name -eq $title) { return $win } } catch { }
        }
        Start-Sleep -Milliseconds 100
    }
    return $null
}
function Write-WatchIni([string]$app, [string]$watchDir, [string]$outDir, [string]$extra = '', [string]$vaultBlock = '') {
    $ini = "[set]`r`nzipDir=$engineDir`r`nresultNotify=1`r`nopenFolderAfter=0`r`nhideRunSize=0`r`n"
    $ini += "watchEnabled=1`r`nwatchRecursive=1`r`nwatchStable=3`r`nwatchInterval=3`r`n"
    $ini += "embeddedAuto=1`r`npassProbeEnabled=1`r`nwinrarFallback=0`r`nbsdtarFallback=0`r`nextractPrecheck=0`r`n"
    $ini += "mojibakeFix=0`r`nlanguage=zh-CN`r`ndelSource=0`r`ndelIntermediate=0`r`ntargetDir=$outDir`r`n" + $extra + "`r`n"
    if ($vaultBlock) { $ini += $vaultBlock.TrimEnd() + "`r`n" }
    $ini += "[watchDirs]`r`n1=$watchDir`r`n"
    [IO.File]::WriteAllText((Join-Path $app 'ArcFlow.ini'), $ini, (New-Object Text.UTF8Encoding($false)))
}
function New-WatchCase([string]$name) {
    $case = Join-Path $tmp $name
    $app = Join-Path $case 'app'
    $watch = Join-Path $case 'watch'
    $out = Join-Path $case 'output'
    New-Item -ItemType Directory -Force -Path $app, $watch, $out | Out-Null
    Copy-Item -LiteralPath $exeSource, $coreSource -Destination $app
    return @{ Root = $case; App = $app; Watch = $watch; Out = $out; Ini = (Join-Path $app 'ArcFlow.ini') }
}
function Start-Watcher($case) {
    $exe = Join-Path $case.App 'ArcFlow.exe'
    $p = Start-Process -FilePath $exe -ArgumentList 'watch' -WorkingDirectory $case.App -PassThru
    [void]$started.Add($p)
    [void]$watcherApps.Add($case.App)
    return $p
}
function Stop-Watcher($proc, $case) {
    try {
        $owner = [ArcFlow.Core.Watch.WatchOwnership]::CurrentOwner()
        if ($owner -and $owner.Pid -eq $proc.Id) {
            [void][ArcFlow.Core.Watch.WatchOwnership]::RequestStop($owner, $case.App, 5000)
        }
    } catch { }
    if (!$proc.HasExited) {
        try { [void]$proc.WaitForExit(5000) } catch { }
    }
    if (!$proc.HasExited) { try { $proc.Kill() } catch { } }
}
function Wait-Record($case, [string]$needle, [int]$timeoutMs = 20000, [string]$expectedResult = '') {
    $records = Join-Path $local 'ArcFlow\watch-records.txt'
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path -LiteralPath $records) {
            $decode = { param($s) $s.Replace('%0A', "`n").Replace('%0D', "`r").Replace('%09', "`t").Replace('%25', '%') }
            foreach ($line in [IO.File]::ReadAllLines($records, [Text.Encoding]::UTF8)) {
                if (!$line.StartsWith("record`t")) { continue }
                $fields = $line.Split("`t") | ForEach-Object { & $decode $_ }
                if (($fields -join '|').Contains($needle) -and (!$expectedResult -or $fields[5] -eq $expectedResult)) { return $fields }
            }
        }
        Start-Sleep -Milliseconds 200
    }
    return $null
}
function Get-WatchStateText {
    $state = Join-Path $local 'ArcFlow\watch-state.txt'
    if (Test-Path -LiteralPath $state) { return [IO.File]::ReadAllText($state, [Text.Encoding]::UTF8) }
    return ''
}
function Wait-StateText([string]$needle, [int]$timeoutMs = 8000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ((Get-WatchStateText).Contains($needle)) { return $true }
        Start-Sleep -Milliseconds 150
    }
    return $false
}
function Wait-File([string]$pattern, [int]$timeoutMs = 20000) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($timeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $hit = Get-ChildItem -Path $pattern -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { return $hit.FullName }
        Start-Sleep -Milliseconds 200
    }
    return ''
}
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$script:extType = [System.WindowsRuntimeSystemExtensions]
$script:listener = [Windows.UI.Notifications.Management.UserNotificationListener, Windows.UI.Notifications.Management, ContentType=WindowsRuntime]::Current
$script:asTaskOp = $script:extType.GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
} | Select-Object -First 1
try {
    $accessTask = $script:asTaskOp.MakeGenericMethod([Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus]).Invoke($null, @($script:listener.RequestAccessAsync()))
    if ($accessTask.Wait(5000)) { Write-Output ('TOAST_ACCESS=' + [string]$accessTask.Result) }
} catch { Write-Output ('TOAST_ACCESS_ERROR=' + $_.Exception.Message) }
function Get-ToastItems {
    $items = @()
    try {
        $op = $script:listener.GetNotificationsAsync([Windows.UI.Notifications.NotificationKinds]::Toast)
        $task = $script:asTaskOp.MakeGenericMethod([System.Collections.Generic.IReadOnlyList[Windows.UI.Notifications.UserNotification]]).Invoke($null, @($op))
        if (!$task.Wait(5000)) { return @() }
        foreach ($n in $task.Result) {
            $texts = @()
            try {
                $binding = $n.Notification.Visual.GetBinding([Windows.UI.Notifications.KnownNotificationBindings]::ToastGeneric)
                if ($binding) {
                    foreach ($textElement in $binding.GetTextElements()) {
                        if ($textElement.Text) { $texts += $textElement.Text }
                    }
                }
            } catch { }
            $title = if ($texts.Count -gt 0) { $texts[0] } else { '' }
            $body = if ($texts.Count -gt 1) { ($texts[1..($texts.Count - 1)] -join "`n") } else { '' }
            $app = ''
            try { $app = $n.AppInfo.DisplayInfo.DisplayName } catch { }
            $items += [pscustomobject]@{ Id = [string]$n.Id; App = $app; Title = $title; Body = $body }
        }
    } catch { }
    return $items
}
function Get-WatchToasts([string[]]$beforeIds) {
    return @(Get-ToastItems | Where-Object { ($beforeIds -notcontains $_.Id) -and ($_.Title -eq 'ArcFlow 下载监视' -or $_.Body -like '*ArcFlow 下载监视*' -or $_.App -like '*ArcFlow*') })
}

try {
    $sampleZip = Join-Path $Fixtures 'sample.zip'
    $secretAes = Join-Path $Fixtures 'secret-aes.zip'
    $vaultFixture = Join-Path $Fixtures 'vault-smartzip416-ask.txt'
    foreach ($f in @($sampleZip, $secretAes, $vaultFixture)) {
        if (!(Test-Path -LiteralPath $f)) { throw "缺少夹具：$f" }
    }

    # ---------- 1) watchAuto=0 prompt window: Extract now / Later, prompted reprocessed after watchAuto=1 ----------
    $case = New-WatchCase 'prompt'
    Write-WatchIni $case.App $case.Watch $case.Out "watchAuto=0`r`nwatchSilent=1`r`nwatchNotifyEnabled=0"
    $watcher = Start-Watcher $case
    Start-Sleep -Seconds 1
    Copy-Item -LiteralPath $sampleZip -Destination (Join-Path $case.Watch 'first.zip')
    $prompt = Wait-Window $watcher 'ArcFlow - 发现可解压的文件' 25000
    $listText = Get-EditValue $prompt
    Check 'prompt window lists ready candidate' ($listText -like '*first.zip*') $listText
    Click-Button $prompt '立即解压'
    $out1 = Wait-File (Join-Path $case.Out 'a.txt') 20000
    Check 'prompt Extract now runs extraction' ($out1 -ne '') $out1
    $rec1 = Wait-Record $case 'first.zip' 15000 '已解压'
    Check 'prompt Extract now record done' ($rec1 -ne $null -and $rec1[5] -eq '已解压') ($rec1 -join '|')
    $promptGone = Find-WindowByTitle 'ArcFlow - 发现可解压的文件' 1500
    Check 'prompt window closed after Extract now' ($promptGone -eq $null)

    Copy-Item -LiteralPath $sampleZip -Destination (Join-Path $case.Watch 'later.zip')
    $prompt2 = Wait-Window $watcher 'ArcFlow - 发现可解压的文件' 25000
    Click-Button $prompt2 '稍后'
    $recLater = Wait-Record $case 'later.zip' 15000 '已提示'
    Check 'prompt Later records prompted' ($recLater -ne $null -and $recLater[5] -eq '已提示' -and ($recLater -join '|').Contains('已选择稍后')) ($recLater -join '|')
    Check 'prompt Later state is prompted' (Wait-StateText 'prompted')
    # Switch to auto while watcher keeps running: prompted item must be reprocessed.
    $iniText = [IO.File]::ReadAllText($case.Ini, [Text.Encoding]::UTF8).Replace('watchAuto=0', 'watchAuto=1')
    [IO.File]::WriteAllText($case.Ini, $iniText, (New-Object Text.UTF8Encoding($false)))
    $recReprocess = Wait-Record $case 'later.zip' 25000 '已解压'
    Check 'prompted item reprocessed after watchAuto=1' ($recReprocess -ne $null -and ($recReprocess -join '|').Contains('已解压')) ($recReprocess -join '|')
    Stop-Watcher $watcher $case

    # ---------- 2) watchSilent=0 encrypted archive: progress + manual password retry + result dialog ----------
    $case2 = New-WatchCase 'display'
    Write-WatchIni $case2.App $case2.Watch $case2.Out "watchAuto=1`r`nwatchSilent=0`r`nwatchNotifyEnabled=0"
    $watcher2 = Start-Watcher $case2
    Start-Sleep -Seconds 1
    Copy-Item -LiteralPath $secretAes -Destination (Join-Path $case2.Watch 'secret-aes.zip')
    $progress = Wait-Window $watcher2 'ArcFlow - 正在解压' 25000
    Check 'display mode shows extraction progress window' ($progress -ne $null)
    $pwDialog = Wait-Window $watcher2 'ArcFlow - 输入压缩包密码' 20000
    Submit-Password $pwDialog 'WrongPassword!'
    $pwRetry = Wait-Window $watcher2 'ArcFlow - 请输入压缩包密码' 20000
    Submit-Password $pwRetry 'ArcFlowPass!'
    $result = Wait-Window $watcher2 'ArcFlow - 解压结果通知' 25000
    $summary = Get-EditValue $result
    Check 'display mode result dialog reports success' ($summary -like '*最终结果：成功*') $summary
    Click-Button $result '确定'
    $recDisplay = Wait-Record $case2 'secret-aes.zip' 15000
    Check 'display mode encrypted extraction recorded done' ($recDisplay -ne $null -and $recDisplay[5] -eq '已解压') ($recDisplay -join '|')
    $leftover = @(Get-ChildItem -LiteralPath $case2.Watch -Filter '*.解压中' -ErrorAction SilentlyContinue)
    Check 'display mode leaves no .解压中 residue' ($leftover.Count -eq 0)
    Stop-Watcher $watcher2 $case2

    # ---------- 3) watchSilent=1 encrypted failure: no UI, actionable hint ----------
    $case3 = New-WatchCase 'silent'
    Write-WatchIni $case3.App $case3.Watch $case3.Out "watchAuto=1`r`nwatchSilent=1`r`nwatchNotifyEnabled=0"
    $watcher3 = Start-Watcher $case3
    Start-Sleep -Seconds 1
    Copy-Item -LiteralPath $secretAes -Destination (Join-Path $case3.Watch 'silent.zip')
    $recSilent = Wait-Record $case3 'silent.zip' 25000 '失败'
    Check 'silent encrypted failure records hint' ($recSilent -ne $null -and $recSilent[5] -eq '失败' -and ($recSilent -join '|').Contains('静默后台模式不弹出手动输入')) ($recSilent -join '|')
    $silentDialog = Find-WindowByTitle 'ArcFlow - 输入压缩包密码' 1200
    Check 'silent encrypted failure shows no password dialog' ($silentDialog -eq $null)
    Stop-Watcher $watcher3 $case3

    # ---------- 4) watchSilent=0 protected password vault unlock dialog -> auto password -> result ----------
    $case4 = New-WatchCase 'vault'
    $vaultBlock = [IO.File]::ReadAllText($vaultFixture, [Text.Encoding]::UTF8)
    Write-WatchIni $case4.App $case4.Watch $case4.Out "watchAuto=1`r`nwatchSilent=0`r`nwatchNotifyEnabled=0" $vaultBlock
    # Synthetic encrypted archive whose password is in the fixture vault library (alpha).
    $alphaSrc = Join-Path $case4.Root 'alpha-src'
    New-Item -ItemType Directory -Force -Path $alphaSrc | Out-Null
    [IO.File]::WriteAllText((Join-Path $alphaSrc 'alpha.txt'), 'vault payload', (New-Object Text.UTF8Encoding($false)))
    & $Engine a -tzip '-palpha' '-mem=AES256' (Join-Path $case4.Root 'alpha.zip') (Join-Path $alphaSrc 'alpha.txt') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '生成 alpha.zip 失败' }
    $watcher4 = Start-Watcher $case4
    Start-Sleep -Seconds 1
    Copy-Item -LiteralPath (Join-Path $case4.Root 'alpha.zip') -Destination (Join-Path $case4.Watch 'alpha.zip')
    $unlock = Wait-Window $watcher4 'ArcFlow - 解锁密码库' 25000
    Submit-Password $unlock 'ParityPass!'
    $result4 = Wait-Window $watcher4 'ArcFlow - 解压结果通知' 25000
    $summary4 = Get-EditValue $result4
    Check 'vault unlock in watch display extraction succeeds' ($summary4 -like '*最终结果：成功*') $summary4
    Click-Button $result4 '确定'
    $recVault = Wait-Record $case4 'alpha.zip' 15000 '已解压'
    Check 'vault unlocked watch extraction recorded done' ($recVault -ne $null -and $recVault[5] -eq '已解压') ($recVault -join '|')
    Stop-Watcher $watcher4 $case4

    # ---------- 5) notification host lifecycle + Run key (watcher exit leaves independent host) ----------
    $case5 = New-WatchCase 'notify'
    Write-WatchIni $case5.App $case5.Watch $case5.Out "watchAuto=1`r`nwatchSilent=1`r`nwatchNotifyEnabled=1`r`nwatchNotifyStartup=1`r`nwatchNotifyExtractStart=1`r`nwatchNotifyExtractDone=1`r`nwatchShowChain=1"
    $watcher5 = Start-Watcher $case5
    $hostProc = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while ([DateTime]::UtcNow -lt $deadline) {
        $cand = Get-CimInstance Win32_Process -Filter "Name='ArcFlow.exe'" | Where-Object { $_.CommandLine -like '*--watch-notify*' -and $_.CommandLine -like "*$($case5.Root)*" }
        if ($cand) { $hostProc = $cand; break }
        # Command line queue dir lives under isolated LOCALAPPDATA, not case root.
        $cand = Get-CimInstance Win32_Process -Filter "Name='ArcFlow.exe'" | Where-Object { $_.CommandLine -like '*--watch-notify*' -and $_.CommandLine -like "*$($case5.Root)*" }
        if (!$cand) {
            $cand = Get-CimInstance Win32_Process -Filter "Name='ArcFlow.exe'" | Where-Object { $_.CommandLine -like '*--watch-notify*' }
        }
        if ($cand) { $hostProc = $cand | Select-Object -First 1; break }
        Start-Sleep -Milliseconds 300
    }
    Check 'notification host process starts for startup notification' ($hostProc -ne $null) ''
    $beforeToastIds = @(Get-ToastItems | ForEach-Object { $_.Id })
    $runKey = ''
    $runDeadline = [DateTime]::UtcNow.AddSeconds(10)
    while ([DateTime]::UtcNow -lt $runDeadline) {
        $runKey = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ArcFlowWatch -ErrorAction SilentlyContinue).ArcFlowWatch
        if ($runKey -and $runKey.Contains($case5.App)) { break }
        Start-Sleep -Milliseconds 200
    }
    Check 'watcher writes isolated ArcFlowWatch Run value' ($runKey -and $runKey.Contains($case5.App)) $runKey
    Copy-Item -LiteralPath $sampleZip -Destination (Join-Path $case5.Watch 'notify.zip')
    $recNotify = Wait-Record $case5 'notify.zip' 25000 '已解压'
    Check 'notify case extracts and records' ($recNotify -ne $null -and $recNotify[5] -eq '已解压') ($recNotify -join '|')
    $newToasts = @()
    $toastDeadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $toastDeadline) {
        $newToasts = Get-WatchToasts $beforeToastIds
        if (@($newToasts | Where-Object { $_.Body -like '*解压完成：notify.zip*' }).Count -gt 0) { break }
        Start-Sleep -Milliseconds 300
    }
    $toastDump = ($newToasts | ForEach-Object { ('[' + $_.App + ']' + $_.Title + '/' + ($_.Body -replace "`r?`n", ' | ')) }) -join ' ;; '
    Check 'real toast notification shows start and done text' (
        @($newToasts | Where-Object { $_.Body -like '*开始解压：notify.zip*' }).Count -ge 1 -and
        @($newToasts | Where-Object { $_.Body -like '*解压完成：notify.zip*' -and $_.Body -like '*结果：成功*' }).Count -ge 1) $toastDump
    $queueDir = Join-Path $local 'ArcFlow\watch-notify'
    Check 'notification queue directory exists' (Test-Path -LiteralPath $queueDir)
    Stop-Watcher $watcher5 $case5
    Start-Sleep -Milliseconds 500
    $hostAfter = Get-CimInstance Win32_Process -Filter "Name='ArcFlow.exe'" | Where-Object { $_.CommandLine -like '*--watch-notify*' -and $_.ProcessId -eq $hostProc.ProcessId }
    Check 'independent notification host survives watcher exit' ($hostAfter -ne $null)
    if ($ClickNotification) {
        if ($PSScriptRoot -ne 'C:\SmartZipTest\scripts') { throw 'Only the isolated interactive harness may click notifications' }
        [ArcFlowWatchUiNative]::keybd_event(0x1b,0,0,[UIntPtr]::Zero)
        [ArcFlowWatchUiNative]::keybd_event(0x1b,0,2,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 300
        [ArcFlowWatchUiNative]::keybd_event(0x5b,0,0,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [ArcFlowWatchUiNative]::keybd_event(0x4e,0,0,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [ArcFlowWatchUiNative]::keybd_event(0x4e,0,2,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 80
        [ArcFlowWatchUiNative]::keybd_event(0x5b,0,2,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 1500
        $rootElement = [Windows.Automation.AutomationElement]::RootElement
        $all = [Windows.Automation.Condition]::TrueCondition
        $card = $null
        foreach ($frame in $rootElement.FindAll([Windows.Automation.TreeScope]::Children, $all)) {
            if ($frame.Current.IsOffscreen -or $frame.Current.ClassName -eq 'Progman') { continue }
            $nodes = $frame.FindAll([Windows.Automation.TreeScope]::Descendants, $all)
            $hits = @($nodes | Where-Object { $_.Current.Name -like '*notify.zip*' })
            Write-Output "frame=$($frame.Current.ClassName) nodes=$($nodes.Count) matches=$($hits.Count)"
            $card = $hits | Where-Object { $_.Current.Name -like '*解压完成*' -and !$_.Current.IsOffscreen } |
                Sort-Object { $_.Current.BoundingRectangle.Height } | Select-Object -First 1
            if ($card) { break }
        }
        if (!$card) {
            Add-Type -AssemblyName System.Windows.Forms,System.Drawing
            $bounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
            $crop = New-Object Drawing.Bitmap(390,350)
            $graphics = [Drawing.Graphics]::FromImage($crop)
            $graphics.CopyFromScreen(($bounds.Width - 390),0,0,0,$crop.Size)
            $crop.Save("$Out\notification.png",[Drawing.Imaging.ImageFormat]::Png)
            $graphics.Dispose()
            $crop.Dispose()
        }
        if ($card) {
            $box = $card.Current.BoundingRectangle
            $x = [int]($box.Left + $box.Width / 2)
            $y = [int]($box.Top + $box.Height / 2)
        } else {
            # Some elevated tester sessions cannot enumerate the shell's CoreWindow via UIA.
            # Verify the synthetic name in the captured card before clicking its text.
            function Await-Result($operation, $type) {
                $script:asTaskOp.MakeGenericMethod($type).Invoke($null, @($operation)).Result
            }
            $file = Await-Result ([Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]::GetFileFromPathAsync("$Out\notification.png")) ([Windows.Storage.StorageFile])
            $stream = Await-Result ($file.OpenAsync(0)) ([Windows.Storage.Streams.IRandomAccessStream,Windows.Storage.Streams,ContentType=WindowsRuntime])
            $decoder = Await-Result ([Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $image = Await-Result ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime])
            $ocrEngine = [Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]::TryCreateFromUserProfileLanguages()
            $ocr = Await-Result ($ocrEngine.RecognizeAsync($image)) ([Windows.Media.Ocr.OcrResult,Windows.Foundation,ContentType=WindowsRuntime])
            $word = $ocr.Lines.Words | Where-Object Text -like '*notify.zip*' | Select-Object -First 1
            Check 'notification center has synthetic completion card' ($null -ne $word)
            $x = $bounds.Width - 390 + [int]$word.BoundingRect.X + 5
            $y = [int]$word.BoundingRect.Y + 5
            $stream.Dispose()
        }
        [void][ArcFlowWatchUiNative]::SetCursorPos($x, $y)
        Start-Sleep -Milliseconds 150
        [ArcFlowWatchUiNative]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
        Start-Sleep -Milliseconds 70
        [ArcFlowWatchUiNative]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
        $shell = New-Object -ComObject Shell.Application
        $opened = $null
        for ($i=0; $i -lt 40 -and !$opened; $i++) {
            Start-Sleep -Milliseconds 250
            $opened = $shell.Windows() | Where-Object { $_.Document.Folder.Self.Path -eq $case5.Out } | Select-Object -First 1
        }
        Check 'click after watcher exit opens product directory' ($null -ne $opened)
        $opened.Quit()
    }
    try { Stop-Process -Id $hostProc.ProcessId -Force -ErrorAction SilentlyContinue } catch { }

    Write-Output ("WATCH_UI_PASS={0}" -f $passes)
} finally {
    foreach ($p in $started) {
        try {
            if (!$p.HasExited) {
                $owner = [ArcFlow.Core.Watch.WatchOwnership]::CurrentOwner()
                if ($owner -and $owner.Pid -eq $p.Id) {
                    $appDir = Split-Path -Parent $p.Path
                    [void][ArcFlow.Core.Watch.WatchOwnership]::RequestStop($owner, $appDir, 3000)
                    [void]$p.WaitForExit(3000)
                }
                if (!$p.HasExited) { $p.Kill() }
            }
        } catch { try { $p.Kill() } catch { } }
    }
    try {
        $hosts = Get-CimInstance Win32_Process -Filter "Name='ArcFlow.exe'" | Where-Object { $_.CommandLine -like '*--watch-notify*' -and $_.CommandLine -like "*$local*" }
        foreach ($h in $hosts) { Stop-Process -Id $h.ProcessId -Force -ErrorAction SilentlyContinue }
    } catch { }
    try {
        $runKey = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ArcFlowWatch -ErrorAction SilentlyContinue).ArcFlowWatch
        if ($runKey -and $runKey.Contains($tmp)) { Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ArcFlowWatch -ErrorAction SilentlyContinue }
    } catch { }
    try {
        $ownerValue = (Get-ItemProperty 'HKCU:\Software\ArcFlowWatchOwner' -Name Owner -ErrorAction SilentlyContinue).Owner
        if ($ownerValue -and $ownerValue.Contains($tmp)) { Remove-ItemProperty 'HKCU:\Software\ArcFlowWatchOwner' -Name Owner -ErrorAction SilentlyContinue }
    } catch { }
    foreach ($k in $oldEnv.Keys) { try { [Environment]::SetEnvironmentVariable($k, $oldEnv[$k]) } catch { } }
    if (!$KeepTemp) { try { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue } catch { } }
}
