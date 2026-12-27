# ArcFlow 独立设置窗口冒烟测试：启动 WPF 界面、切换一个设置、确认写入 SmartZip.ini 后关闭。
param([string]$Artifacts = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = Split-Path -Parent $PSScriptRoot
if (!$Artifacts) { $Artifacts = Join-Path $root 'artifacts' }
$exe = Join-Path $Artifacts 'ArcFlow.Settings.exe'
$core = Join-Path $Artifacts 'ArcFlow.Core.dll'
if (!(Test-Path $exe) -or !(Test-Path $core)) { throw '找不到 ArcFlow.Settings.exe / ArcFlow.Core.dll，请先运行 build.ps1。' }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('arcflow-ui-smoke-' + [guid]::NewGuid().ToString('N'))
$tmp = [IO.Path]::GetFullPath($tmp)
try {
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    Copy-Item -LiteralPath $exe, $core -Destination $tmp
    $p = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList '--standalone' -WorkingDirectory $tmp -PassThru
    $window = $null
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        $p.Refresh()
        if ($p.HasExited) { throw '设置窗口提前退出' }
        if ($p.MainWindowHandle -ne 0) { break }
    }
    $p.Refresh()
    if ($p.MainWindowHandle -eq 0) { throw '未找到设置窗口' }
    if ($p.MainWindowTitle -ne 'SmartZip 设置') { throw "窗口标题不符：$($p.MainWindowTitle)" }
    $win = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    $cond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '简洁模式')
    $el = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
    if (!$el) { throw '找不到「简洁模式」开关' }
    $pattern = $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $pattern.Toggle()
    $saved = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 150
        $line = Select-String -Path (Join-Path $tmp 'SmartZip.ini') -Pattern '^compactSettings=' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($line -and $line.Line -match '=1$') { $saved = $true; break }
    }
    if (!$saved) { throw '设置未写入 SmartZip.ini' }
    $p.Refresh()
    if ($p.HasExited) { throw '保存后设置窗口异常退出' }
    $p.CloseMainWindow() | Out-Null
    if (!$p.WaitForExit(4000)) { try { $p.Kill() } catch { } }
    Write-Output 'UI SMOKE PASS'
}
finally {
    if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}
