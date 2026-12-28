param(
    [switch]$NoRun,
    [switch]$NoPackage,
    [string]$Version = '',
    [string]$SevenZipSource = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$framework = Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET\Framework\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (!(Test-Path $csc)) { throw "csc.exe not found: $csc" }
if (!$Version) {
    $infoPath = Join-Path $root 'src\ArcFlow.Cli\AssemblyInfo.cs'
    $infoText = Get-Content -LiteralPath $infoPath -Raw -Encoding UTF8
    $m = [regex]::Match($infoText, 'AssemblyInformationalVersion\("([^"]+)"\)')
    if (!$m.Success) { throw "无法从 $infoPath 读取版本号" }
    $Version = $m.Groups[1].Value
}
$artifacts = Join-Path $root 'artifacts'
if (Test-Path -LiteralPath $artifacts) { Remove-Item -LiteralPath $artifacts -Recurse -Force }
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$appDir = Join-Path $root 'src\ArcFlow.App'
$icon = Join-Path $appDir 'Resources\ico.ico'
$coreDll = Join-Path $artifacts 'ArcFlow.Core.dll'
$coreFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Core') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
& $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$coreDll" /r:System.dll /r:System.Core.dll /r:Microsoft.VisualBasic.dll @coreFiles
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Core build failed' }
$cliExe = Join-Path $artifacts 'ArcFlow.exe'
$cliFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'src\ArcFlow.Cli') -Recurse -Filter '*.cs' -File | ForEach-Object FullName)
$cliArgs = @(
    '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', "/out:$cliExe",
    "/win32icon:$icon",
    '/r:System.dll', '/r:System.Core.dll', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', "/r:$coreDll"
) + $cliFiles
& $csc @cliArgs
if ($LASTEXITCODE -ne 0) { throw 'ArcFlow.Cli build failed' }
$settingsExe = Join-Path $artifacts 'ArcFlow.Settings.exe'
$uiFiles = @(Get-ChildItem -LiteralPath (Join-Path $appDir 'UI') -Filter '*.cs' -File | ForEach-Object FullName)
$settingsArgs = @(
    '/nologo', '/target:winexe', '/optimize+', '/codepage:65001', "/out:$settingsExe",
    "/win32icon:$icon",
    "/resource:$icon,ArcFlow.ico",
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

if (!$NoPackage) {
    if (!$SevenZipSource) {
        $fetcher = Join-Path $root 'tools\get-7zip-zstd.ps1'
        if (!(Test-Path -LiteralPath $fetcher)) { throw "缺少 7-Zip ZS 准备脚本：$fetcher" }
        try { $SevenZipSource = & $fetcher | Select-Object -Last 1 }
        catch { throw ("准备 7-Zip ZS 失败：" + $_.Exception.Message + "；可用 -SevenZipSource 指定包含 7z.exe 的目录。") }
    }
    if (!$SevenZipSource -or !(Test-Path -LiteralPath (Join-Path $SevenZipSource '7z.exe'))) {
        throw "7-Zip 目录无效（缺少 7z.exe）：$SevenZipSource"
    }
    $releases = Join-Path $root 'Releases'
    New-Item -ItemType Directory -Path $releases -Force | Out-Null
    $latest = Join-Path $releases 'latest'
    if (Test-Path -LiteralPath $latest) {
        $latestItem = Get-Item -LiteralPath $latest -Force
        if ($latestItem.LinkType) { [IO.Directory]::Delete($latest, $false) }
        else { Remove-Item -LiteralPath $latest -Recurse -Force }
    }
    $package = Join-Path $releases ("ArcFlow_" + $Version)
    $preservedDir = Join-Path ([IO.Path]::GetTempPath()) ("arcflow-state-" + [guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $package) {
        $preservedFiles = @(Get-ChildItem -LiteralPath $package -File | Where-Object {
            $_.Name -match '^(ArcFlow|SmartZip)\.ini($|\.)|^(ArcFlow|SmartZip)\.log$|^(log|cmdLog)\.txt$'
        })
        if ($preservedFiles.Count -gt 0) {
            New-Item -ItemType Directory -Path $preservedDir -Force | Out-Null
            foreach ($f in $preservedFiles) { Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $preservedDir $f.Name) -Force }
        }
        Remove-Item -LiteralPath $package -Recurse -Force
    }
    New-Item -ItemType Directory -Path $package -Force | Out-Null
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
    if ($SevenZipSource) {
        $dest7 = Join-Path $package '7-zip'
        Copy-Item -LiteralPath $SevenZipSource -Destination $dest7 -Recurse -Force
        Remove-Item -LiteralPath (Join-Path $dest7 'Uninstall.exe') -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath (Join-Path $dest7 'descript.ion') -Force -ErrorAction SilentlyContinue
    }
    $tarSource = Join-Path ([Environment]::GetFolderPath('Windows')) 'System32\tar.exe'
    if (Test-Path -LiteralPath $tarSource) {
        Copy-Item -LiteralPath $tarSource -Destination (Join-Path $package 'tar.exe') -Force
    } else {
        Write-Warning '未找到系统 tar.exe，bsdtar 兜底将依赖用户本机。'
    }
    $zipPath = Join-Path $releases ("ArcFlow_" + $Version + ".zip")
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($package, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    if (Test-Path -LiteralPath $preservedDir) {
        foreach ($f in Get-ChildItem -LiteralPath $preservedDir -File) {
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $package $f.Name) -Force
        }
        Remove-Item -LiteralPath $preservedDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    New-Item -ItemType Junction -Path $latest -Target $package | Out-Null
    Write-Host "版本: $Version"
    Write-Host "构建中间产物（含测试程序）: $artifacts"
    Write-Host "发布目录: $package"
    Write-Host "最新版链接: $latest -> $package"
    Write-Host "程序入口: $(Join-Path $latest 'ArcFlow.exe')"
    Write-Host "压缩包: $zipPath"
    Write-Host ("SHA256: " + (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash)
}

if (!$NoRun) {
    & $testExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
