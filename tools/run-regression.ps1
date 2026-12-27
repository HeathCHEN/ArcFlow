# ArcFlow 回归测试统一入口。
# Profiles:
#   quick    : 构建（不可跳过时）+ ArcFlow.Tests.exe 核心回归
#   headless : 同 quick
#   ui       : 核心回归 + tests/ui-smoke.ps1 设置/预览 UI 自动化冒烟
#   full     : 核心回归 + UI 冒烟
param(
    [ValidateSet('quick', 'headless', 'ui', 'full')]
    [string]$Profile = 'headless',
    [switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$root) { $root = (Get-Location).Path }
$runRoot = Join-Path ([IO.Path]::GetTempPath()) ('arcflow-regression-' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '-' + $PID)
$oldLocal = $env:LOCALAPPDATA; $oldTemp = $env:TEMP; $oldTmp = $env:TMP
New-Item -ItemType Directory -Path (Join-Path $runRoot 'localappdata'), (Join-Path $runRoot 'temp') -Force | Out-Null
$env:LOCALAPPDATA = Join-Path $runRoot 'localappdata'
$env:TEMP = Join-Path $runRoot 'temp'
$env:TMP = Join-Path $runRoot 'temp'
try {
    $testExe = Join-Path $root 'artifacts\ArcFlow.Tests.exe'
    if (!$NoBuild) {
        & (Join-Path $root 'build.ps1') -NoRun
        if ($LASTEXITCODE -ne 0) { throw 'ArcFlow build failed' }
    }
    if (!(Test-Path -LiteralPath $testExe)) { throw "缺少测试程序：$testExe" }
    & $testExe
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if ($Profile -eq 'ui' -or $Profile -eq 'full') {
        & (Join-Path $root 'tests\ui-smoke.ps1')
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    Write-Output ("ARCFLOW REGRESSION PASS [" + $Profile + "]")
}
finally {
    $env:LOCALAPPDATA = $oldLocal
    $env:TEMP = $oldTemp
    $env:TMP = $oldTmp
    try { Remove-Item -LiteralPath $runRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
}