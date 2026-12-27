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
& $csc /nologo /target:exe /optimize+ /codepage:65001 "/out:$cliExe" /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/r:$coreDll" @cliFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Cli build failed' }
$appDir = Join-Path $root 'src\ArcFlow.App'
$settingsExe = Join-Path $artifacts 'ArcFlow.Settings.exe'
$uiFiles = @(Get-ChildItem -LiteralPath (Join-Path $appDir 'UI') -Filter '*.cs' -File | ForEach-Object FullName)
$settingsArgs = @(
    '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', "/out:$settingsExe",
    "/win32icon:$(Join-Path $appDir 'Resources\ico.ico')",
    "/resource:$(Join-Path $appDir 'Resources\ico.ico'),ArcFlow.ico",
    "/resource:$(Join-Path $appDir 'UI\SettingsStyles.xaml'),SettingsStyles.xaml",
    "/resource:$(Join-Path $appDir 'UI\SettingsControls.xaml'),SettingsControls.xaml",
    "/resource:$(Join-Path $appDir 'Resources\ReleaseNotes.txt'),ReleaseNotes.txt",
    "/resource:$(Join-Path $appDir 'Resources\ReleaseNotes.en.txt'),ReleaseNotes.en.txt",
    "/resource:$(Join-Path $appDir 'UI\LocalizationStrings.tsv'),LocalizationStrings.tsv",
    "/resource:$(Join-Path $appDir 'UI\LocalizationExtra.tsv'),LocalizationExtra.tsv",
    "/r:$(Join-Path $framework 'WPF\WindowsBase.dll')",
    "/r:$(Join-Path $framework 'WPF\PresentationCore.dll')",
    "/r:$(Join-Path $framework 'WPF\PresentationFramework.dll')",
    "/r:$(Join-Path $framework 'System.Xaml.dll')", '/r:System.Windows.Forms.dll',
    "/r:$coreDll"
) + $uiFiles
& $csc @settingsArgs
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.App build failed' }
$testExe = Join-Path $artifacts 'ArcFlow.Tests.exe'
$testFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'tests\ArcFlow.Tests') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
& $csc /nologo /target:exe /optimize+ /codepage:65001 "/out:$testExe" /r:System.dll /r:System.Core.dll "/r:$coreDll" @testFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Tests build failed' }
$packagingDir = Join-Path $root 'packaging'
if (Test-Path -LiteralPath $packagingDir) {
    foreach ($file in Get-ChildItem -LiteralPath $packagingDir -File) {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $artifacts $file.Name) -Force
    }
}
$licensePath = Join-Path $root 'LICENSE'
if (Test-Path -LiteralPath $licensePath) {
    Copy-Item -LiteralPath $licensePath -Destination (Join-Path $artifacts 'LICENSE') -Force
}
if (!$NoRun) {
    & $testExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
