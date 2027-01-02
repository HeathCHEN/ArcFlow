param([switch]$IsolatedDesktop)
$ErrorActionPreference = 'Stop'
if (!$IsolatedDesktop -or $PSScriptRoot -ne 'C:\SmartZipTest\scripts') { throw 'Requires disposable SmartZipTest11 harness' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
$base = 'C:\SmartZipTest'
$env:ARCFLOW_DISABLE_LEGACY_DISCOVERY = '1'
$env:ARCFLOW_DISABLE_CLIPBOARD = '1'
function Find($root, $name) {
    $root.FindFirst(4, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $name))
}
function Screenshot($window, $name) {
    Start-Sleep -Milliseconds 450
    $r = $window.Current.BoundingRectangle
    $image = [Drawing.Bitmap]::new([int]$r.Width,[int]$r.Height)
    $g = [Drawing.Graphics]::FromImage($image)
    try {
        $g.CopyFromScreen($r.X,$r.Y,0,0,$image.Size)
        $image.Save("$base\out\$name.png",[Drawing.Imaging.ImageFormat]::Png)
    } finally { $g.Dispose(); $image.Dispose() }
}
function Toggle($name) {
    (Find $window $name).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    Start-Sleep -Milliseconds 400
}
foreach ($lang in 'zh-CN','en') {
    $en = $lang -eq 'en'
    $theme = if ($en) { 'dark' } else { 'light' }
    $app = (New-Item -ItemType Directory "$base\bin\pipeline-$lang").FullName
    Copy-Item "$base\bin\ArcFlow*.exe","$base\bin\ArcFlow.Core.dll" $app
    $env:LOCALAPPDATA = "$app\local"
    $env:APPDATA = "$app\roaming"
    [IO.File]::WriteAllText("$app\ArcFlow.ini", "[set]`r`nlanguage=$lang`r`nappearance=$theme`r`nwatchEnabled=0`r`nautoUpdate=0`r`n")
    $log = @(
        '[2027-01-01 15:20:30] C:\demo\D114+.7z.001'
        '  结果: 成功'
        '  任务: 3F3BA47D-7F9A-4CA7-989B-7B94F00E0332 x'
        '  计时: 1'
        '  总耗时: 54198'
        '  阶段: 1 0 0 14 ok step 准备解压'
        '  阶段: 2 0 14 203 ok step 识别压缩包'
        '  阶段: 3 0 217 51313 ok step 读取压缩包'
        '  阶段: 4 0 51530 100 ok step 整理输出'
        '  阶段: 5 0 51630 2400 ok step 提交产物'
        '  阶段: 6 0 54030 164 ok step 修复乱码文件名'
        '  阶段: 7 0 54194 4 ok step 调用乱码处理软件'
        '  密码使用: 1'
        '  密码: demo-secret'
        '  输入: C:\demo\D114+.7z.001'
        '  输出: 42 个文件 / 12240656793 字节'
        foreach ($i in 1..42) { "  产物: C:\demo\output\data$i.xp3" }
        '  - 密码候选: 3 个'
        '  - 密码匹配: 7-Zip'
        '  - 空间预检通过：12240656793 字节'
        foreach ($i in 1..42) { "  - 移动: C:\demo\output\data$i.xp3" }
    )
    [IO.File]::WriteAllText("$app\ArcFlow.log", ($log -join "`n"))
    $p = Start-Process "$app\ArcFlow.Settings.exe" -WorkingDirectory $app -ArgumentList '--task-list' -PassThru
    try {
        $row = $null
        for ($i=0; $i -lt 50 -and !$row; $i++) {
            Start-Sleep -Milliseconds 300
            $p.Refresh()
            if ($p.MainWindowHandle -eq [IntPtr]::Zero) { continue }
            $window = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
            $row = $window.FindFirst(4, [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::DataItem))
        }
        if (!$row) { throw 'Missing task' }
        $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 1100
        $pipeline = Find $window @('任务流水线','Task pipeline')[[int]$en]
        Screenshot $window "$lang-$theme"
        $labels = @($pipeline.FindAll(4,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
        $labels | Set-Content "$base\out\$lang.txt" -Encoding UTF8
        $text = $labels -join '|'
        foreach ($value in @('demo-secret','11.40 GB','data1.xp3',@('移动 42 项','Moved: 42')[[int]$en],
            @('读取压缩包','Reading archive')[[int]$en],@('调用乱码处理软件','Opening filename repair tool')[[int]$en])) {
            if (!$text.Contains($value)) { throw "Missing $value" }
        }
        if ($text -match 'data42\.xp3' -or ($en -and $text -match '[一-鿿]') -or $text -match '密码 \*\*\*|Password \*\*\*') { throw 'Wrong password display, expanded or untranslated pipeline' }
        $toggle = Find $pipeline @('显示全部产物明细','Show all output details')[[int]$en]
        if (!$toggle) { throw 'Missing output details toggle' }
        $toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 500
        $expanded = @($pipeline.FindAll(4,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join '|'
        $expanded | Set-Content "$base\out\$lang-expanded.txt" -Encoding UTF8
        if ($expanded -notmatch 'data42\.xp3') { throw 'Expanded output details missing items' }
        if ($en -and $expanded -match '[一-鿿]') { throw ('Untranslated expanded output details: ' + (([regex]::Matches($expanded,'[一-鿿]+') | ForEach-Object Value | Select-Object -Unique) -join ',')) }
        Screenshot $window "$lang-expanded"
        $collapse = Find $pipeline @('收起产物明细','Hide output details')[[int]$en]
        if (!$collapse) { throw 'Missing collapse output details toggle' }
        $collapse.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Start-Sleep -Milliseconds 500
        $collapsed = @($pipeline.FindAll(4,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }) -join '|'
        if ($collapsed -match 'data42.xp3') { throw 'Output details did not collapse' }
        $scroll = $pipeline.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) {
            $scroll.SetScrollPercent(-1,100)
            Screenshot $window "$lang-end"
        }
        $last = Find $pipeline @('调用乱码处理软件','Opening filename repair tool')[[int]$en]
        if (!$last -or $last.Current.IsOffscreen) { throw 'Last station not reachable' }
        foreach ($button in @(@('打开产物','Open output')[[int]$en],@('复制路径','Copy path')[[int]$en])) {
            if (!(Find $window $button).Current.IsEnabled) { throw "Disabled $button" }
        }
        Toggle @('显示瀑布图','Show timeline')[[int]$en]
        if (!(Find $window @('时间轴起点','Timeline start')[[int]$en])) { throw 'Missing timeline' }
        Screenshot $window "$lang-timeline"
        Toggle @('显示原始日志','Show raw log')[[int]$en]
        $raw = Find $window @('任务文字详情','Task text details')[[int]$en]
        $detail = $raw.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern).DocumentRange.GetText(-1)
        if ($detail -notmatch 'demo-secret' -or $detail -notmatch 'data42.xp3' -or $detail -match '密码: \*\*\*') { throw 'Incorrect log' }
        Toggle @('显示流水线','Show pipeline')[[int]$en]
        $window.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(820,650)
        Start-Sleep -Milliseconds 350
        $pipeline = Find $window @('任务流水线','Task pipeline')[[int]$en]
        $pipeline.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern).SetScrollPercent(-1,0)
        Screenshot $window "$lang-narrow"
        $first = Find $pipeline @('准备解压','Preparing extraction')[[int]$en]
        if (!$first -or $first.Current.IsOffscreen) { throw 'First station clipped at narrow width' }
        "PASS $lang $theme pipeline, outputs, actions, timeline, unprotected password"
    } finally {
        if (!$p.HasExited) { [void]$p.CloseMainWindow(); if (!$p.WaitForExit(3000)) { Stop-Process -Id $p.Id } }
    }
}
