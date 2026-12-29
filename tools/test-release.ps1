# Pure PowerShell contract checks. No compiler, applications, installed tools or network required.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'release-helpers.ps1')

function Assert-ReleaseCondition([bool]$Value, [string]$Name) {
    if (!$Value) { throw "FAIL $Name" }
    Write-Host "PASS $Name"
}

function New-FakePackage([string]$Content) {
    $path = Join-Path $sandbox $Content
    [IO.Directory]::CreateDirectory($path) | Out-Null
    [IO.File]::WriteAllText((Join-Path $path 'app.txt'), $Content)
    [IO.File]::WriteAllText("$path.zip", $Content)
    return $path
}

$root = Split-Path -Parent $PSScriptRoot
$info = Get-Content -LiteralPath (Join-Path $root 'src\ArcFlow.Cli\AssemblyInfo.cs') -Raw -Encoding UTF8
$version = [regex]::Match($info, 'AssemblyInformationalVersion\("([^"]+)"\)').Groups[1].Value
$notes = & (Join-Path $PSScriptRoot 'get-release-notes.ps1') -Version $version
Assert-ReleaseCondition ($notes -match '(?m)^- \S' -and $notes -notmatch '(?m)^\s*(?:\[\d+\.|={3,}|ArcFlow\s+\d+\.\d+\.\d+\s*$)') 'release notes contain only the current section'
$parent = [IO.Path]::GetTempPath().TrimEnd('\')
$id = [guid]::NewGuid().ToString('N')
$sandbox = Join-Path $parent "af-tree-$id"
New-Item -ItemType Directory -Path $sandbox | Out-Null
$releases = Join-Path $sandbox 'Releases'
$latest = Join-Path $releases 'latest'
try {
    $first = New-FakePackage 'first'
    $initial = Publish-ArcFlowPackage $releases $first "$first.zip" '1.2.3' -Accepted
    $files = @('ArcFlow.ini', 'ArcFlow-导入前-1.ini', 'ArcFlow-重置前-2.ini', 'personal\private.bin', '.unlisted')
    foreach ($file in $files) {
        $path = Join-Path $initial.Package $file
        [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
        [IO.File]::WriteAllText($path, "original-$file")
    }
    $pending = New-FakePackage 'pending'
    $unverified = Publish-ArcFlowPackage $releases $pending "$pending.zip" '1.2.3'
    Assert-ReleaseCondition (!$unverified.Accepted -and [IO.File]::ReadAllText((Join-Path $latest 'app.txt')) -eq 'first') 'unverified build does not promote'
    $failed = New-FakePackage 'failed'
    $rejected = $false
    try { Publish-ArcFlowPackage $releases $failed "$failed.missing" '1.2.3' -Accepted }
    catch { $rejected = $true }
    Assert-ReleaseCondition ($rejected -and [IO.File]::ReadAllText((Join-Path $latest 'app.txt')) -eq 'first') 'failed publish preserves latest'
    $second = New-FakePackage 'second'
    $accepted = Publish-ArcFlowPackage $releases $second "$second.zip" '1.2.3' -Accepted
    Assert-ReleaseCondition ($initial.Package -ne $accepted.Package -and [IO.File]::ReadAllText((Join-Path $latest 'app.txt')) -eq 'second') 'same-version build switches latest after acceptance'
    Assert-ReleaseCondition ([IO.File]::ReadAllText($initial.Zip) -eq 'first' -and [IO.File]::ReadAllText($accepted.Zip) -eq 'second') 'old ZIP survives'
    foreach ($file in $files) {
        Assert-ReleaseCondition ([IO.File]::ReadAllText((Join-Path $initial.Package $file)) -ceq "original-$file" -and
            !(Test-Path -LiteralPath (Join-Path $accepted.Package $file))) "old file preserved outside new package: $file"
    }
    $ordinary = Join-Path $sandbox 'ordinary'
    $regular = Join-Path $ordinary 'latest'
    [IO.Directory]::CreateDirectory($regular) | Out-Null
    $marker = Join-Path $regular 'keep'
    [IO.File]::WriteAllText($marker, 'preserve')
    $blocked = New-FakePackage 'blocked'
    $rejected = $false
    try { Publish-ArcFlowPackage $ordinary $blocked "$blocked.zip" '1.2.3' -Accepted }
    catch { $rejected = $_.Exception.Message -like '*not a junction*' }
    Assert-ReleaseCondition ($rejected -and [IO.File]::ReadAllText($marker) -eq 'preserve') 'ordinary latest directory blocks publication'
    $incomplete = New-FakePackage 'incomplete'
    foreach ($file in '7z.exe', '7zFM.exe', '7zG.exe') { [IO.File]::WriteAllText((Join-Path $incomplete $file), 'stub') }
    $rejected = $false
    try { Assert-ArcFlowEngine $incomplete -FilesOnly } catch { $rejected = $true }
    Assert-ReleaseCondition $rejected 'engine without DLL is rejected before execution'
}
finally {
    if ((Split-Path -Parent $sandbox) -eq $parent -and (Split-Path -Leaf $sandbox) -eq "af-tree-$id" -and
        !((Get-Item -LiteralPath $sandbox -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        if (Test-Path -LiteralPath $releases) {
            foreach ($item in Get-ChildItem -LiteralPath $releases -Force) {
                if ($item.LinkType -eq 'Junction') { [IO.Directory]::Delete($item.FullName, $false) }
            }
        }
        Remove-Item -LiteralPath $sandbox -Recurse -Force
    }
}
