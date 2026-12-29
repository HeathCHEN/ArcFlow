# Shared by the fetcher, the package acceptance step and the synthetic release-tree tests.
function Assert-ArcFlowEngine([string]$Directory, [switch]$FilesOnly) {
    foreach ($file in '7z.exe', '7z.dll', '7zG.exe', '7zFM.exe') {
        $item = Get-Item -LiteralPath (Join-Path $Directory $file) -Force -ErrorAction Stop
        if ($item.PSIsContainer -or !$item.Length -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Invalid engine component: $file"
        }
    }
    if ($FilesOnly) { return }
    $methods = & (Join-Path $Directory '7z.exe') i
    if ($LASTEXITCODE -ne 0) { throw "Cannot list codecs: $Directory" }
    foreach ($codec in 'ZSTD', 'Brotli', 'LZ4', 'LZ5', 'Lizard') {
        if (!($methods -match ("\b" + $codec + "\b"))) { throw "7-Zip ZS codec missing: $codec" }
    }
}

function Assert-ArcFlowDirectory([string]$Path) {
    $dir = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
    while ($dir) {
        if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Output cannot traverse a link: $($dir.FullName)"
        }
        $dir = $dir.Parent
    }
    [IO.Directory]::CreateDirectory($Path) | Out-Null
}

function Get-ArcFlowLatest([string]$Releases) {
    # Enumerate the parent so a dangling junction is not mistaken for a free name.
    $entry = Get-ChildItem -LiteralPath $Releases -Force | Where-Object Name -eq 'latest'
    if ($entry -and (!$entry.PSIsContainer -or $entry.LinkType -ne 'Junction')) {
        throw "Releases\latest is not a junction. Move it aside manually before packaging. Nothing was removed."
    }
    return $entry
}

function Publish-ArcFlowPackage([string]$Releases, [string]$Package, [string]$Zip, [string]$Version, [switch]$Accepted) {
    Assert-ArcFlowDirectory $Releases
    if ($Version -notmatch '^\d+(?:\.\d+){2,3}(?:[-+][A-Za-z0-9.-]+)?$') { throw "Invalid version: $Version" }
    if (![IO.Directory]::Exists($Package) -or ![IO.File]::Exists($Zip)) { throw 'Incomplete package staging tree' }
    $old = Get-ArcFlowLatest $Releases
    $id = [guid]::NewGuid().ToString('N')
    $name = "ArcFlow_$Version"
    # Never replace a previous portable installation or its archive, even on same-version rebuilds.
    if (Get-ChildItem -LiteralPath $Releases -Force | Where-Object { $_.Name -in $name, "$name.zip" }) {
        $name += "-$id"
    }
    $target = Join-Path $Releases $name
    $archive = "$target.zip"
    [IO.Directory]::Move($Package, $target)
    [IO.File]::Move($Zip, $archive)
    if ($Accepted) {
        $latest = Join-Path $Releases 'latest'
        $next = Join-Path $Releases ".next-$id"
        $backup = Join-Path $Releases ".previous-$id"
        New-Item -ItemType Junction -Path $next -Target $target -ErrorAction Stop | Out-Null
        if ($old) { [IO.Directory]::Move($latest, $backup) }
        try { [IO.Directory]::Move($next, $latest) }
        catch {
            if ($old) { [IO.Directory]::Move($backup, $latest) }
            throw
        }
        if ($old) {
            # Only remove the previous junction itself. Its target is never cleaned.
            try {
                if ((Get-Item -LiteralPath $backup -Force).LinkType -eq 'Junction') {
                    [IO.Directory]::Delete($backup, $false)
                }
            }
            catch { Write-Warning "Previous junction retained at $backup" }
        }
    }
    [pscustomobject]@{ Package = $target; Zip = $archive; Accepted = [bool]$Accepted }
}
