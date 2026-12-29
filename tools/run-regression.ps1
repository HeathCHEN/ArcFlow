# quick / pure: no children or engine. headless: pure + engine. ui: isolated desktop. full: all three.
param(
    [ValidateSet('quick', 'pure', 'headless', 'engine', 'ui', 'full')]
    [string]$Profile = 'headless',
    [switch]$NoBuild,
    [string]$OutputRoot = '',
    [switch]$Strict,
    [switch]$IsolatedDesktop
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$desktop = $Profile -in 'ui', 'full'
if ($desktop -and !$IsolatedDesktop) {
    throw 'UI requires a disposable Windows desktop and -IsolatedDesktop. The settings host reads the desktop profile.'
}
$oldFixtures = $env:ARCFLOW_FIXTURES
$parent = [IO.Path]::GetTempPath().TrimEnd('\')
$runId = [guid]::NewGuid().ToString('N')
$runRoot = Join-Path $parent "af-reg-$runId"
New-Item -ItemType Directory -Path $runRoot | Out-Null
try {
    if (!$oldFixtures) { $env:ARCFLOW_FIXTURES = Join-Path $root 'tests' }
    if (!$OutputRoot) {
        $OutputRoot = if ($NoBuild) { $root } else { $runRoot }
    }
    if (!$NoBuild) {
        & (Join-Path $root 'build.ps1') -NoRun -NoPackage -OutputRoot $OutputRoot
    }
    $artifacts = Join-Path $OutputRoot 'artifacts'
    $isolated = Join-Path $runRoot 'bin'
    New-Item -ItemType Directory -Path $isolated | Out-Null
    foreach ($file in 'ArcFlow.Tests.exe', 'ArcFlow.Core.dll', 'ArcFlow.exe', 'ArcFlow.Settings.exe') {
        $src = Join-Path $artifacts $file
        if (Test-Path -LiteralPath $src -PathType Leaf) { Copy-Item -LiteralPath $src -Destination $isolated }
    }
    $group = switch ($Profile) {
        'quick' { 'pure' }
        'pure' { 'pure' }
        'engine' { 'engine' }
        'ui' { '' }
        default { 'all' }
    }
    if ($group) {
        $testArgs = @($group)
        if ($Strict) { $testArgs += '--strict' }
        & (Join-Path $isolated 'ArcFlow.Tests.exe') @testArgs
        if ($LASTEXITCODE -ne 0) { throw "Regression failed ($group, exit $LASTEXITCODE)" }
    }
    if ($desktop) {
        & (Join-Path $root 'tests\ui-smoke.ps1') -Artifacts $isolated -IsolatedDesktop -Strict:$Strict
    }
}
finally {
    $env:ARCFLOW_FIXTURES = $oldFixtures
    if ((Split-Path -Parent $runRoot) -eq $parent -and (Split-Path -Leaf $runRoot) -eq "af-reg-$runId" -and
        !((Get-Item -LiteralPath $runRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $runRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
