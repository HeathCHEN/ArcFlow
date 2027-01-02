param(
    [switch]$NoRun,
    [switch]$NoPackage,
    [string]$Version = '',
    [string]$SevenZipSource = '',
    [string]$OutputRoot = $PSScriptRoot,
    [switch]$StrictTests
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'tools\release-helpers.ps1')
$OutputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
Assert-ArcFlowDirectory $OutputRoot
$framework = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET\Framework\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw "csc.exe not found: $csc" }
$info = Get-Content -LiteralPath (Join-Path $root 'src\ArcFlow.Cli\AssemblyInfo.cs') -Raw -Encoding UTF8
$assemblyVersion = [regex]::Match($info, 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value
if ($assemblyVersion -notmatch '^\d+(?:\.\d+){2,3}(?:[-+][A-Za-z0-9.-]+)?$' -or ($Version -and $Version -cne $assemblyVersion)) {
    throw "Invalid or inconsistent version: $Version / $assemblyVersion"
}
$Version = $assemblyVersion
if (!$NoPackage) {
    $releases = Join-Path $OutputRoot 'Releases'
    Assert-ArcFlowDirectory $releases
    $null = Get-ArcFlowLatest $releases
    $null = & (Join-Path $root 'tools\get-release-notes.ps1') -Version $Version
}
$runId = [guid]::NewGuid().ToString('N')
$stage = Join-Path $OutputRoot ".build-$runId"
$artifacts = Join-Path $stage 'artifacts'
New-Item -ItemType Directory -Path $artifacts | Out-Null
$oldFixtures = $env:ARCFLOW_FIXTURES
$oldEngine = $env:ARCFLOW_TEST_7Z
try {
    $appDir = Join-Path $root 'src\ArcFlow.App'
    $icon = Join-Path $appDir 'Resources\ico.ico'
    $coreDll = Join-Path $artifacts 'ArcFlow.Core.dll'
    $coreFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Core') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
    $translations = @(
        "/resource:$(Join-Path $appDir 'UI\LocalizationStrings.tsv'),LocalizationStrings.tsv",
        "/resource:$(Join-Path $appDir 'UI\LocalizationExtra.tsv'),LocalizationExtra.tsv"
    )
    & $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$coreDll" /r:System.dll /r:System.Core.dll /r:Microsoft.VisualBasic.dll @translations @coreFiles
    if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Core build failed' }
    $cliExe = Join-Path $artifacts 'ArcFlow.exe'
    $cliFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Cli') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
    # Keep the shell host standalone (including copies without ArcFlow.Settings.exe).
    # Loose XAML names its assembly explicitly; bind the same templates to the host.
    $desktopResources = @("/resource:$icon,ArcFlow.ico")
    foreach ($file in 'SettingsStyles.xaml','SettingsControls.xaml','SettingsTheme.cs','SettingsControlFrame.cs','SettingsKeyboardFocus.cs','SettingsNumberBox.cs') {
        $copy = Join-Path $stage $file
        $source = [IO.File]::ReadAllText((Join-Path $appDir "UI\$file"))
        [IO.File]::WriteAllText($copy, $source.Replace('assembly=ArcFlow.Settings','assembly=ArcFlow').Replace('namespace ArcFlow.Settings','namespace ArcFlow.Desktop').Replace('clr-namespace:ArcFlow.Settings','clr-namespace:ArcFlow.Desktop'))
        if ($file.EndsWith('.cs')) { $cliFiles += $copy }
        else { $desktopResources += "/resource:$copy,$file" }
    }
    $cliArgs = @(
        '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', "/out:$cliExe",
        "/win32icon:$icon",
        "/r:$(Join-Path $framework 'WPF\WindowsBase.dll')",
        "/r:$(Join-Path $framework 'WPF\PresentationCore.dll')",
        "/r:$(Join-Path $framework 'WPF\PresentationFramework.dll')",
        "/r:$(Join-Path $framework 'WPF\WindowsFormsIntegration.dll')",
        "/r:$(Join-Path $framework 'System.Xaml.dll')",
        '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', "/r:$coreDll"
    ) + $desktopResources + $cliFiles
    & $csc @cliArgs
    if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Cli build failed' }
    $settingsExe = Join-Path $artifacts 'ArcFlow.Settings.exe'
    $uiFiles = @(Get-ChildItem -LiteralPath (Join-Path $appDir 'UI') -Filter '*.cs' -File | ForEach-Object FullName)
    # Link the WPF factory into both desktop hosts without a runtime dependency between executables.
    foreach ($file in 'ConveyorFactory.cs','ConveyorPath.cs') {
        $copy = Join-Path $stage $file
        $source = [IO.File]::ReadAllText((Join-Path $root "src\ArcFlow.Cli\$file"))
        [IO.File]::WriteAllText($copy, $source.Replace('namespace ArcFlow.Cli','namespace ArcFlow.Settings'))
        $uiFiles += $copy
    }
    $settingsArgs = @(
        '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', "/out:$settingsExe",
        "/win32icon:$icon",
        "/resource:$icon,ArcFlow.ico",
        "/resource:$(Join-Path $appDir 'UI\SettingsStyles.xaml'),SettingsStyles.xaml",
        "/resource:$(Join-Path $appDir 'UI\SettingsControls.xaml'),SettingsControls.xaml",
        "/resource:$(Join-Path $appDir 'Resources\ReleaseNotes.txt'),ReleaseNotes.txt",
        "/resource:$(Join-Path $appDir 'Resources\ReleaseNotes.en.txt'),ReleaseNotes.en.txt",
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
    $testArgs = @('/nologo', '/target:exe', '/optimize+', '/codepage:65001', "/out:$testExe",
        '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll',
        '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Web.Extensions.dll',
        "/r:$(Join-Path $framework 'WPF\WindowsBase.dll')",
        "/r:$(Join-Path $framework 'WPF\PresentationCore.dll')",
        "/r:$(Join-Path $framework 'WPF\PresentationFramework.dll')",
        "/r:$(Join-Path $framework 'System.Xaml.dll')", "/r:$coreDll", "/r:$cliExe", "/r:$settingsExe") + $testFiles
    & $csc @testArgs
    if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Tests build failed' }

    # Only refresh these outputs. Run the tests from fresh binaries, never from a used portable directory.
    $published = Join-Path $OutputRoot 'artifacts'
    Assert-ArcFlowDirectory $published
    foreach ($file in 'ArcFlow.Core.dll', 'ArcFlow.exe', 'ArcFlow.Settings.exe', 'ArcFlow.Tests.exe') {
        $dest = Join-Path $published $file
        $copy = Join-Path $stage $file
        [IO.File]::Copy((Join-Path $artifacts $file), $copy)
        if ([IO.File]::Exists($dest)) {
            if ([IO.File]::GetAttributes($dest) -band [IO.FileAttributes]::ReparsePoint) { throw "Linked artifact: $dest" }
            [IO.File]::Replace($copy, $dest, "$copy.old")
        } else { [IO.File]::Move($copy, $dest) }
    }
    Write-Host "Artifacts: $published"
    if (!$oldFixtures) { $env:ARCFLOW_FIXTURES = Join-Path $root 'tests' }
    if (!$NoRun) {
        $testArgs = @('pure')
        if (!$NoPackage -or $StrictTests) { $testArgs += '--strict' }
        & $testExe @testArgs
        if ($LASTEXITCODE -ne 0) { throw 'Pure regression failed' }
    }
    if ($NoPackage) { return }

    if (!$SevenZipSource) {
        $SevenZipSource = & (Join-Path $root 'tools\get-7zip-zstd.ps1') -Destination (Join-Path $OutputRoot 'build\7-zip-zstd')
    }
    $SevenZipSource = (Get-Item -LiteralPath $SevenZipSource -ErrorAction Stop).FullName
    Assert-ArcFlowEngine $SevenZipSource -FilesOnly
    if ($stage.StartsWith($SevenZipSource.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The engine directory cannot contain the staging directory'
    }
    $package = Join-Path $stage 'package'
    New-Item -ItemType Directory -Path $package | Out-Null
    foreach ($name in @('ArcFlow.exe', 'ArcFlow.Settings.exe', 'ArcFlow.Core.dll')) {
        Copy-Item -LiteralPath (Join-Path $artifacts $name) -Destination (Join-Path $package $name) -Force
    }
    $packagingDir = Join-Path $root 'packaging'
    $featureSource = Join-Path $packagingDir '功能说明.md'
    if (Test-Path -LiteralPath $featureSource) {
        $feature = [IO.File]::ReadAllText($featureSource, [Text.Encoding]::UTF8).Replace('{{VERSION}}', $Version)
        [IO.File]::WriteAllText((Join-Path $package '功能说明.md'), $feature, (New-Object System.Text.UTF8Encoding($false)))
    }
    foreach ($name in @('使用说明.txt', '更新说明.txt', 'ReleaseNotes.en.txt', 'ArcFlow-Agent.md', 'ArcFlow-default.ini.template', '日文乱码处理软件.exe')) {
        $source = Join-Path $packagingDir $name
        if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $package $name) -Force }
    }
    $license = Join-Path $root 'LICENSE'
    if (Test-Path -LiteralPath $license) {
        Copy-Item -LiteralPath $license -Destination (Join-Path $package 'LICENSE') -Force
    }
    foreach ($name in @('README.md', 'ini.md')) {
        $source = Join-Path $root $name
        if (!(Test-Path -LiteralPath $source)) { continue }
        $text = [IO.File]::ReadAllText($source, [Text.Encoding]::UTF8)
        if ($name -eq 'README.md') {
            $text = $text.Replace('packaging/功能说明.md', '功能说明.md')
            $text = $text.Replace('packaging/使用说明.txt', '使用说明.txt')
            $text = $text.Replace('packaging/ArcFlow-Agent.md', 'ArcFlow-Agent.md')
            $text = $text.Replace('packaging/更新说明.txt', '更新说明.txt')
            $text = $text.Replace('packaging/ReleaseNotes.en.txt', 'ReleaseNotes.en.txt')
        }
        [IO.File]::WriteAllText((Join-Path $package $name), $text, (New-Object System.Text.UTF8Encoding($false)))
    }
    $dest7 = Join-Path $package '7-zip'
    New-Item -ItemType Directory -Path $dest7 | Out-Null
    Get-ChildItem -LiteralPath $SevenZipSource -Force | Where-Object { $_.Name -notin 'Uninstall.exe', 'descript.ion' } |
        Copy-Item -Destination $dest7 -Recurse -Force
    $tarSource = Join-Path ([Environment]::GetFolderPath('Windows')) 'System32\tar.exe'
    if (Test-Path -LiteralPath $tarSource) {
        Copy-Item -LiteralPath $tarSource -Destination (Join-Path $package 'tar.exe') -Force
    } else {
        Write-Warning '未找到系统 tar.exe，bsdtar 兜底将依赖用户本机。'
    }
    $zipPath = Join-Path $stage "ArcFlow_$Version.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    if (!$NoRun) {
        $unpacked = Join-Path $stage 'verify'
        [IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $unpacked)
        foreach ($file in 'ArcFlow.exe', 'ArcFlow.Core.dll', 'ArcFlow.Settings.exe', 'ArcFlow-default.ini.template',
            'ArcFlow-Agent.md', 'README.md', 'ini.md', 'LICENSE', '功能说明.md', '使用说明.txt', '更新说明.txt', 'ReleaseNotes.en.txt') {
            if (!(Test-Path -LiteralPath (Join-Path $unpacked $file) -PathType Leaf)) { throw "Missing in ZIP: $file" }
        }
        if (Get-ChildItem -LiteralPath $unpacked -Force | Where-Object { $_.Name -match '\.(ini|log)$|^ArcFlow\.Tests\.exe$' }) {
            throw 'Unexpected user state or test executable in ZIP'
        }
        $bundled = Join-Path $unpacked '7-zip'
        Assert-ArcFlowEngine $bundled
        $env:ARCFLOW_TEST_7Z = Join-Path $bundled '7z.exe'
        & $env:ARCFLOW_TEST_7Z t -y $zipPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Bundled engine failed ZIP integrity check' }
        # The test host copies the CLI and Core from this exact unzipped package to disposable sandboxes.
        Copy-Item -LiteralPath $testExe -Destination $unpacked
        & (Join-Path $unpacked 'ArcFlow.Tests.exe') engine --strict
        if ($LASTEXITCODE -ne 0) { throw 'Packaged CLI / 7-Zip ZS regression failed' }
        if ((Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash -ne $hash) { throw 'ZIP changed during verification' }
    }
    $result = Publish-ArcFlowPackage $releases $package $zipPath $Version -Accepted:(!$NoRun)
    Write-Host "Package: $($result.Package)"
    Write-Host "ZIP: $($result.Zip)"
    Write-Host "SHA256: $hash"
    if ($result.Accepted) { Write-Host "PASS latest -> $($result.Package)" }
    else { Write-Warning 'SKIP package acceptance (-NoRun). latest unchanged.' }
}
finally {
    $env:ARCFLOW_FIXTURES = $oldFixtures
    $env:ARCFLOW_TEST_7Z = $oldEngine
    if ([IO.Path]::GetFullPath($stage) -eq (Join-Path $OutputRoot ".build-$runId") -and
        (Split-Path -Parent $stage) -eq $OutputRoot.TrimEnd('\') -and
        !((Get-Item -LiteralPath $stage -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
