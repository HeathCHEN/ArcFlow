# 准备随包分发的 7-Zip ZS（官方 7-Zip + zstd/brotli/lz4/lz5/lizard 编解码器）。
# 版本与 SHA-256 固定，已存在同版本时直接复用；需要联网下载安装包。
[CmdletBinding()]
param(
    [string]$Destination = (Join-Path $PSScriptRoot '..\build\7-zip-zstd'),
    [string]$Tag = 'v26.05-v1.5.7-R1',
    [string]$Asset = '7z26.05-zstd-x64.exe',
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256 = '430E398037520A52A35DEDF45472EB3EA62073B7BF53BFDD37D2B663F50F5530',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$Destination = [IO.Path]::GetFullPath($Destination)
. (Join-Path $PSScriptRoot 'release-helpers.ps1')
if ($Asset -notmatch '^[\w.-]+\.exe$' -or $Tag -notmatch '^v[\w.-]+$') { throw 'Invalid asset name or tag' }
Assert-ArcFlowDirectory (Split-Path -Parent $Destination)

function Get-BundledSevenZipVersion([string]$dir) {
    $exe = Join-Path $dir '7z.exe'
    if (-not (Test-Path -LiteralPath $exe)) { return $null }
    try { $v = (Get-Item -LiteralPath $exe).VersionInfo; return [version]::new($v.FileMajorPart, $v.FileMinorPart) } catch { return $null }
}

$wanted = [version](($Tag -replace '^v', '') -replace '-.*$', '')
if (Test-Path -LiteralPath $Destination) {
    Assert-ArcFlowDirectory $Destination
    if (!$Force -and (Get-BundledSevenZipVersion $Destination) -eq $wanted) {
        try {
            Assert-ArcFlowEngine $Destination
            return $Destination
        }
        catch { Write-Warning "Ignoring incomplete cache: $_" }
    }
    # Preserve existing directories (including user-supplied ones) on refresh.
    $Destination += '-' + [guid]::NewGuid().ToString('N')
}

$sevenZip = $null
foreach ($candidate in @('C:\Program Files\7-Zip\7z.exe', (Join-Path $PSScriptRoot '..\build\7-zip\7z.exe'))) {
    if (Test-Path $candidate) { $sevenZip = $candidate; break }
}
if (-not $sevenZip) {
    $cmd = Get-Command 7z.exe -ErrorAction SilentlyContinue
    if ($cmd) { $sevenZip = $cmd.Source }
}
if (-not $sevenZip) {
    throw '需要本机已安装 7-Zip（或把 7z.exe 加入 PATH）来解包 7-Zip ZS 安装程序'
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('7z-zstd-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp -Force | Out-Null
try {
    $installer = Join-Path $temp $Asset
    $url = "https://github.com/mcmilk/7-Zip-zstd/releases/download/$Tag/$Asset"
    Write-Host "下载 7-Zip ZS：$url"
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $installer -TimeoutSec 300
    $hash = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
    if ($hash -ne $Sha256) {
        throw "7-Zip ZS 安装包 SHA-256 不匹配：$hash"
    }

    $extract = Join-Path $temp 'x'
    New-Item -ItemType Directory -Path $extract -Force | Out-Null
    & $sevenZip x $installer ("-o" + $extract) -y | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "解包 7-Zip ZS 失败（exit $LASTEXITCODE）" }
    Assert-ArcFlowEngine $extract
    if ((Get-BundledSevenZipVersion $extract) -ne $wanted) { throw 'Unexpected 7-Zip ZS version' }
    New-Item -ItemType Directory -Path $Destination | Out-Null
    Get-ChildItem -LiteralPath $extract -Force | Where-Object { $_.Name -notin 'Uninstall.exe', 'descript.ion' } |
        Copy-Item -Destination $Destination -Recurse -Force
    Assert-ArcFlowEngine $Destination
    Write-Host ("7-Zip ZS 已就绪：" + (Get-Item (Join-Path $Destination '7z.exe')).VersionInfo.FileVersion + " → $Destination")
    return $Destination
} finally {
    if ([IO.Path]::GetDirectoryName($temp) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        (Split-Path $temp -Leaf) -match '^7z-zstd-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}
