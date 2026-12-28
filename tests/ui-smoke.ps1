# ArcFlow 独立设置窗口冒烟测试：启动 WPF 界面、切换一个设置、确认写入 ArcFlow.ini 后关闭。
param([string]$Artifacts = '')
$ErrorActionPreference = 'Stop'
$env:ARCFLOW_DISABLE_LEGACY_DISCOVERY = '1'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = Split-Path -Parent $PSScriptRoot
if (!$Artifacts) { $Artifacts = Join-Path $root 'artifacts' }
$exe = Join-Path $Artifacts 'ArcFlow.Settings.exe'
$core = Join-Path $Artifacts 'ArcFlow.Core.dll'
$cli = Join-Path $Artifacts 'ArcFlow.exe'
if (!(Test-Path $exe) -or !(Test-Path $core) -or !(Test-Path $cli)) { throw '找不到 ArcFlow.Settings.exe / ArcFlow.Core.dll / ArcFlow.exe，请先运行 build.ps1。' }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('arcflow-ui-smoke-' + [guid]::NewGuid().ToString('N'))
$tmp = [IO.Path]::GetFullPath($tmp)
$p = $null
$preview = $null
try {
    New-Item -ItemType Directory -Path $tmp -Force | Out-Null
    Copy-Item -LiteralPath $exe, $core, $cli -Destination $tmp
    $freshIni = Join-Path $PSScriptRoot 'SmartZip416-fresh.ini'
    if (Test-Path -LiteralPath $freshIni) {
        Copy-Item -LiteralPath $freshIni -Destination (Join-Path $tmp 'ArcFlow.ini')
        if (Test-Path -LiteralPath 'C:\Program Files\7-Zip\7z.exe') {
            $iniPath = Join-Path $tmp 'ArcFlow.ini'
            $outDir = Join-Path $tmp 'out'
            New-Item -ItemType Directory -Path $outDir -Force | Out-Null
            $iniText = [IO.File]::ReadAllText($iniPath)
            $iniText = [regex]::Replace($iniText, '(?m)^zipDir=.*$', 'zipDir=C:\Program Files\7-Zip')
            $iniText = [regex]::Replace($iniText, '(?m)^targetDir=.*$', 'targetDir=' + $outDir)
            [IO.File]::WriteAllText($iniPath, $iniText, (New-Object Text.UTF8Encoding($false)))
        }
        $pw = "`r`n[password]`r`n1=secret-one`r`n2=secret-two`r`n`r`n[passwordSort]`r`n1=3`r`n2=0`r`n`r`n[passwordCategories]`r`nlastId=1`r`n1=Work`r`n`r`n[passwordCategory]`r`n2=1`r`n"
        [IO.File]::AppendAllText((Join-Path $tmp 'ArcFlow.ini'), $pw, (New-Object Text.UTF8Encoding($false)))
    }
    $log = "[2026-01-01 00:00:00] C:\temp\demo.zip`n  结果: 成功`n  任务: TESTID1234 x`n  计时: 1`n  提交: 1`n  开始: 2`n  结束: 12`n  总耗时: 10`n  输入: C:\temp\demo.zip`n  产物: C:\temp\out\a.txt`n  - [0] 解压 <--> C:\temp\demo.zip`n  - 输出: 1 个文件 / 14 字节`n===== SmartZip log =====`n"
    [IO.File]::WriteAllText((Join-Path $tmp 'ArcFlow.log'), $log, (New-Object Text.UTF8Encoding($false)))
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
    if ($p.MainWindowTitle -ne 'ArcFlow 设置') { throw "窗口标题不符：$($p.MainWindowTitle)" }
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
        $line = Select-String -Path (Join-Path $tmp 'ArcFlow.ini') -Pattern '^compactSettings=' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($line -and $line.Line -match '=1$') { $saved = $true; break }
    }
    if (!$saved) { throw '设置未写入 ArcFlow.ini' }
    $taskNavCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '打开任务列表')
    $taskNav = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $taskNavCond)
    if (!$taskNav) { throw '找不到「打开任务列表」按钮' }
    $taskNav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 700
    $rowCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'C:\temp\demo.zip')
    $row = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $rowCond)
    if (!$row) { throw '任务列表未显示日志中的任务行' }
    $pwNavCond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, '密码库')))
    $pwNav = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $pwNavCond)
    if (!$pwNav) { throw '找不到「打开密码库」按钮' }
    $pwNav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 900
    $pwCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, 'secret-one')
    $pwRow = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $pwCond)
    if (!$pwRow) { throw '密码库页面未显示已保存密码' }
    $p.Refresh()
    if ($p.HasExited) { throw '保存后设置窗口异常退出' }
    $p.CloseMainWindow() | Out-Null
    if (!$p.WaitForExit(4000)) { try { $p.Kill() } catch { } }

    # 预览窗口独立冒烟：读取 sample.zip 并显示 a.txt，然后点击智能解压。
    $sampleZip = Join-Path $root 'tests\fixtures\sample.zip'
    if (Test-Path -LiteralPath $sampleZip) {
        $previewZip = Join-Path $tmp 'sample.zip'
        Copy-Item -LiteralPath $sampleZip -Destination $previewZip -Force
        $preview = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList @('--preview', $previewZip) -WorkingDirectory $tmp -PassThru
        $previewReady = $false
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $preview.Refresh()
            if ($preview.HasExited) { throw '预览窗口提前退出' }
            if ($preview.MainWindowHandle -ne 0) { $previewReady = $true; break }
        }
        if (!$previewReady) { throw '未找到预览窗口' }
        if ($preview.MainWindowTitle -ne 'ArcFlow - 解压前预览') { throw "预览窗口标题不符：$($preview.MainWindowTitle)" }
        $previewWin = [System.Windows.Automation.AutomationElement]::FromHandle($preview.MainWindowHandle)
        $treeCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, 'a.txt')
        $treeItem = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $treeCond)
        if (!$treeItem) { throw '预览树未显示 a.txt' }
        $treeItem.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 400
        $oneCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '解压此文件')))
        $oneBtn = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $oneCond)
        if (!$oneBtn -or !$oneBtn.Current.IsEnabled) { throw '预览「解压此文件」不可用' }
        $oneBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $oneExtracted = $false
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 200
            if (Test-Path -LiteralPath (Join-Path $outDir 'a.txt')) { $oneExtracted = $true; break }
        }
        if (!$oneExtracted) { throw '预览解压此文件未生成产物' }
        Remove-Item -LiteralPath (Join-Path $outDir 'a.txt') -Force
        $checkCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, '选择 a.txt')
        $check = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $checkCond)
        if (!$check) { throw '找不到预览文件勾选框' }
        $check.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 400
        $manyCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '解压选中 (1)')))
        $manyBtn = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $manyCond)
        if (!$manyBtn -or !$manyBtn.Current.IsEnabled) { throw '预览「解压选中」不可用' }
        $manyBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $manyExtracted = $false
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 200
            if (Test-Path -LiteralPath (Join-Path $outDir 'a.txt')) { $manyExtracted = $true; break }
        }
        if (!$manyExtracted) { throw '预览批量解压未生成产物' }
        Remove-Item -LiteralPath (Join-Path $outDir 'a.txt') -Force
        $extractCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '智能解压')))
        $extractBtn = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $extractCond)
        if (!$extractBtn) { throw '找不到预览「智能解压」按钮' }
        $extractBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $extracted = $false
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 200
            if (Test-Path -LiteralPath (Join-Path $outDir 'a.txt')) { $extracted = $true; break }
        }
        if (!$extracted) { throw '预览智能解压未生成产物' }
        if (!$preview.WaitForExit(4000)) { try { $preview.Kill() } catch { } }
    }

    # 预览内层压缩包冒烟：nested.zip -> inner.zip -> deep.txt。
    $nestedZipFixture = Join-Path $root 'tests\fixtures\nested.zip'
    if (Test-Path -LiteralPath $nestedZipFixture) {
        $nestedZip = Join-Path $tmp 'nested.zip'
        Copy-Item -LiteralPath $nestedZipFixture -Destination $nestedZip -Force
        $preview = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList @('--preview', $nestedZip) -WorkingDirectory $tmp -PassThru
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $preview.Refresh()
            if ($preview.HasExited) { throw '嵌套预览窗口提前退出' }
            if ($preview.MainWindowHandle -ne 0) { break }
        }
        Start-Sleep -Milliseconds 500
        $previewWin = [System.Windows.Automation.AutomationElement]::FromHandle($preview.MainWindowHandle)
        $innerCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, 'inner.zip')
        $innerItem = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $innerCond)
        if (!$innerItem) { throw '嵌套预览未显示 inner.zip' }
        $deepItem = $null
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 200
            $deepCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, 'deep.txt')
            $deepItem = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $deepCond)
            if ($deepItem) { break }
        }
        if (!$deepItem) { throw '预览自动展开未显示 deep.txt' }
        $preview.CloseMainWindow() | Out-Null
        if (!$preview.WaitForExit(4000)) { try { $preview.Kill() } catch { } }
    }

    # 内嵌压缩包预览：zip 内的 polyglot.zip.mp4 应探测出内藏 ZIP 并显示 a.txt。
    $embedFixture = Join-Path $root 'tests\fixtures\embedded-in-zip.zip'
    if (Test-Path -LiteralPath $embedFixture) {
        $embedZip = Join-Path $tmp 'embedded-in-zip.zip'
        Copy-Item -LiteralPath $embedFixture -Destination $embedZip -Force
        $preview = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList @('--preview', $embedZip) -WorkingDirectory $tmp -PassThru
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $preview.Refresh()
            if ($preview.HasExited) { throw '内嵌预览窗口提前退出' }
            if ($preview.MainWindowHandle -ne 0) { break }
        }
        Start-Sleep -Milliseconds 700
        $previewWin = [System.Windows.Automation.AutomationElement]::FromHandle($preview.MainWindowHandle)
        $embedItem = $null
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $embedCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, 'a.txt')
            $embedItem = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $embedCond)
            if ($embedItem) { break }
        }
        if (!$embedItem) { throw '内嵌预览未显示探测出的 a.txt' }
        $preview.CloseMainWindow() | Out-Null
        if (!$preview.WaitForExit(4000)) { try { $preview.Kill() } catch { } }
    }

    # 加密压缩包预览：应显示锁定状态和输入密码入口。
    $hpFixture = Join-Path $root 'tests\fixtures\secret-header.7z'
    if (Test-Path -LiteralPath $hpFixture) {
        $hpZip = Join-Path $tmp 'secret-header.7z'
        Copy-Item -LiteralPath $hpFixture -Destination $hpZip -Force
        $preview = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList @('--preview', $hpZip) -WorkingDirectory $tmp -PassThru
        for ($i = 0; $i -lt 40; $i++) {
            Start-Sleep -Milliseconds 250
            $preview.Refresh()
            if ($preview.HasExited) { throw '加密预览窗口提前退出' }
            if ($preview.MainWindowHandle -ne 0) { break }
        }
        Start-Sleep -Milliseconds 600
        $previewWin = [System.Windows.Automation.AutomationElement]::FromHandle($preview.MainWindowHandle)
        $lockedCond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, '需要密码才能查看目录')
        $lockedText = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $lockedCond)
        if (!$lockedText) { throw '加密预览未显示锁定状态' }
        $unlockCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '输入密码预览')))
        $unlockBtn = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $unlockCond)
        if (!$unlockBtn) { throw '加密预览缺少输入密码入口' }
        $unlockBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 700
        $root = [System.Windows.Automation.AutomationElement]::RootElement
        $pwEditCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Edit)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '密码')))
        $pwEdit = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $pwEditCond)
        if (!$pwEdit) { throw '找不到预览密码输入框' }
        $pwEdit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('ArcFlowPass!')
        $okCond = New-Object System.Windows.Automation.AndCondition(
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
                [System.Windows.Automation.ControlType]::Button)),
            (New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, '确定')))
        $okBtn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $okCond)
        if (!$okBtn) { throw '找不到密码确认按钮' }
        $okBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $unlockedItem = $null
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 200
            $unlockedCond = New-Object System.Windows.Automation.PropertyCondition(
                [System.Windows.Automation.AutomationElement]::NameProperty, 'a.txt')
            $unlockedItem = $previewWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $unlockedCond)
            if ($unlockedItem) { break }
        }
        if (!$unlockedItem) { throw '密码解锁后未显示目录条目' }
        $preview.CloseMainWindow() | Out-Null
        if (!$preview.WaitForExit(4000)) { try { $preview.Kill() } catch { } }
    }

    # 重置设置冒烟：从常规页触发并确认对话框，验证备份和重置生效。
    $p = Start-Process -FilePath (Join-Path $tmp 'ArcFlow.Settings.exe') -ArgumentList '--standalone' -WorkingDirectory $tmp -PassThru
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        $p.Refresh()
        if ($p.HasExited) { throw '设置窗口重置测试提前退出' }
        if ($p.MainWindowHandle -ne 0) { break }
    }
    $resetWin = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
    $navCond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, '常规')))
    $generalNav = $resetWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $navCond)
    if (!$generalNav) { throw '找不到「常规」设置页' }
    $generalNav.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 500
    $resetAllCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, '重置所有设置')
    $resetAll = $resetWin.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $resetAllCond)
    if (!$resetAll) { throw '找不到「重置所有设置」按钮' }
    $resetAll.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 700
    $confirmCond = New-Object System.Windows.Automation.AndCondition(
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
            [System.Windows.Automation.ControlType]::Button)),
        (New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::NameProperty, '重置')))
    $confirm = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
        [System.Windows.Automation.TreeScope]::Descendants, $confirmCond)
    if (!$confirm) { throw '找不到重置确认按钮' }
    $confirm.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 900
    $backups = @(Get-ChildItem -LiteralPath $tmp -Filter 'ArcFlow-重置前-*.ini' -ErrorAction SilentlyContinue)
    if ($backups.Count -lt 1) { throw '重置设置未生成 ArcFlow 备份' }
    $resetIni = Get-Content -LiteralPath (Join-Path $tmp 'ArcFlow.ini') -Raw -Encoding UTF8
    if ($resetIni -match '(?m)^compactSettings=1\s*$') { throw '重置设置未恢复 compactSettings' }
    Write-Output 'UI SMOKE PASS'
}
finally {
    foreach ($proc in @($p, $preview)) {
        if ($proc -and -not $proc.HasExited) { try { $proc.Kill() } catch { } }
    }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
}
