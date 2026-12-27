param([switch]$NoRun)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$framework = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET\Framework\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (!(Test-Path $csc)) { throw "csc.exe not found: $csc" }
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$coreDll = Join-Path $artifacts 'ArcFlow.Core.dll'
$coreFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Core') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
& $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$coreDll" /r:System.dll /r:System.Core.dll /r:Microsoft.VisualBasic.dll @coreFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Core build failed' }
$cliExe = Join-Path $artifacts 'ArcFlow.exe'
$cliFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Cli') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
& $csc /nologo /target:exe /optimize+ /codepage:65001 "/out:$cliExe" /r:System.dll /r:System.Core.dll "/r:$coreDll" @cliFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Cli build failed' }
$testExe = Join-Path $artifacts 'ArcFlow.Tests.exe'
$testFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'tests\ArcFlow.Tests') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
& $csc /nologo /target:exe /optimize+ /codepage:65001 "/out:$testExe" /r:System.dll /r:System.Core.dll "/r:$coreDll" @testFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Tests build failed' }
if (!$NoRun) {
    & $testExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
