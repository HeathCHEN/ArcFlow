param([switch]$IsolatedDesktop)
$ErrorActionPreference = 'Stop'
if (!$IsolatedDesktop -or $PSScriptRoot -ne 'C:\SmartZipTest\scripts') { throw 'Requires disposable SmartZipTest11 harness' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
$base = 'C:\SmartZipTest'
$app = (New-Item -ItemType Directory "$base\bin\english").FullName
Copy-Item "$base\bin\ArcFlow*.exe","$base\bin\ArcFlow.Core.dll" $app
$env:LOCALAPPDATA = "$app\local"
$env:APPDATA = "$app\roaming"
$env:ARCFLOW_DISABLE_LEGACY_DISCOVERY = '1'
$env:ARCFLOW_DISABLE_CLIPBOARD = '1'
[IO.File]::WriteAllText("$app\ArcFlow.ini", "[set]`r`nlanguage=en`r`nzipDir=$base\7z`r`nwatchEnabled=0`r`nresultNotify=1`r`ndelSource=0`r`nopenFolderAfter=0`r`nhideRunSize=0`r`n")
Copy-Item "$base\fixtures\sample.zip","$base\fixtures\secret-header.7z" $app
function Test-Dialog($name,$arguments,$title) {
    $p = Start-Process "$app\ArcFlow.exe" -WorkingDirectory $app -ArgumentList $arguments -PassThru
    try {
        $dialog = $null
        for ($i=0; $i -lt 80 -and !$dialog; $i++) {
            Start-Sleep -Milliseconds 250
            $ids = @(Get-Process ArcFlow* | Where-Object Path -like "$app\*" | ForEach-Object Id)
            foreach ($w in [Windows.Automation.AutomationElement]::RootElement.FindAll(2,[Windows.Automation.Condition]::TrueCondition)) {
                if ($ids -notcontains $w.Current.ProcessId) { continue }
                if ($w.Current.Name -match $title) { $dialog=$w; break }
                $dialog = $w.FindAll(4,[Windows.Automation.Condition]::TrueCondition) |
                    Where-Object { $_.Current.Name -match $title } | Select-Object -First 1
                if ($dialog) { break }
            }
        }
        if (!$dialog) { throw "Missing $name : $title" }
        Start-Sleep -Milliseconds 1100
        $r = $dialog.Current.BoundingRectangle
        $image = [Drawing.Bitmap]::new([int]$r.Width,[int]$r.Height)
        $g = [Drawing.Graphics]::FromImage($image)
        try {
            $g.CopyFromScreen($r.X,$r.Y,0,0,$image.Size)
            $image.Save("$base\out\en-$name.png",[Drawing.Imaging.ImageFormat]::Png)
        } finally { $g.Dispose(); $image.Dispose() }
        $labels = foreach ($node in $dialog.FindAll(4,[Windows.Automation.Condition]::TrueCondition)) {
            if (!$node.Current.IsOffscreen) {
                $node.Current.Name
                if (($node.Current.ControlType -eq [Windows.Automation.ControlType]::Edit -or $node.Current.Name -eq 'Result summary') -and !$node.Current.IsPassword) {
                    $pattern = $null
                    if ($node.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$pattern)) { $pattern.Current.Value }
                    if ($node.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$pattern)) { $pattern.DocumentRange.GetText(-1) }
                }
            }
        }
        $remaining = @($labels | Where-Object { $_ -match '[一-鿿]' -and $_ -notmatch '简体中文|\.解压中|日文乱码处理软件\.exe' } | Sort-Object -Unique)
        if ($remaining.Count) { throw "$name untranslated: $($remaining -join ' | ')" }
        if ($name -eq 'check' -and ($labels -join ' ') -notmatch 'Check complete: 1 passed') { throw "Missing aggregate: $($labels -join ' ')" }
        "PASS $name $($dialog.Current.Name) visible labels=$($labels.Count)"
        $dialog.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
        [void]$p.WaitForExit(1800)
    } finally {
        Get-Process ArcFlow* | Where-Object Path -like "$app\*" | ForEach-Object { Stop-Process -Id $_.Id }
    }
}
$failed = 0
foreach ($case in @(
    @('settings','--standalone','^ArcFlow Settings$'),
    @('preview',"--shell preview `"$app\sample.zip`"",'ArcFlow - Preview'),
    @('password',"x `"$app\secret-header.7z`"",'ArcFlow - Enter archive password'),
    @('extract',"x `"$app\sample.zip`"",'ArcFlow - Extraction result'),
    @('check',"t --notify=on `"$app\sample.zip`"",'ArcFlow - Check results'),
    @('codepage',"xc `"$app\sample.zip`"",'ArcFlow · Filename encoding'),
    @('copy',"copy --notify=on --to=$app\copy `"$app\sample.zip`"",'ArcFlow · Success'),
    @('compress',"a --notify=on `"$app\sample.zip`"",'ArcFlow · Success')
)) {
    try { Test-Dialog @case } catch { "FAIL $($case[0]) line $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)"; $failed++ }
}
if ($failed) { throw "$failed English desktop cases failed" }
