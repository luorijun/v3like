param(
    [switch]$Pack,
    [string]$Url
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $PSScriptRoot
$repoPrefix = [System.IO.Path]::GetFullPath($repoRoot).TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
$manifestPath = Join-Path $PSScriptRoot 'assets.json'
$artifactsDir = Join-Path $repoRoot 'artifacts'

if (!(Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Asset manifest was not found: $manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($manifest.url) -or $null -eq $manifest.files -or $manifest.files.Count -eq 0) {
    throw "Asset manifest '$manifestPath' must define 'url' and at least one file entry."
}

function Resolve-RepoRelativePath([string]$relativePath) {
    if ([string]::IsNullOrWhiteSpace($relativePath) -or [System.IO.Path]::IsPathRooted($relativePath)) {
        throw "Asset path '$relativePath' must be relative to the repository root."
    }
    $normalized = $relativePath -replace '/', [System.IO.Path]::DirectorySeparatorChar
    $fullPath = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $normalized))
    if (!$fullPath.StartsWith($repoPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Asset path '$relativePath' escapes the repository root."
    }
    return $fullPath
}

function Get-Sha256Upper([string]$filePath) {
    return (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash.ToUpperInvariant()
}

if ($Pack) {
    $targetUrl = if ([string]::IsNullOrWhiteSpace($Url)) { [string]$manifest.url } else { $Url.Trim() }
    $uri = [System.Uri]$targetUrl
    $zipName = [System.IO.Path]::GetFileName($uri.AbsolutePath)
    if ([string]::IsNullOrWhiteSpace($zipName) -or !$zipName.EndsWith('.zip', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Asset manifest URL '$targetUrl' must end with a .zip filename."
    }

    $updatedFiles = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $manifest.files) {
        $fullPath = Resolve-RepoRelativePath $entry.path
        if (!(Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            throw "Cannot pack missing asset '$($entry.path)' ($fullPath)."
        }
        $hash = Get-Sha256Upper $fullPath
        $updatedFiles.Add([pscustomobject]@{
            path = ($entry.path -replace '\\', '/')
            sha256 = $hash
        })
    }

    New-Item -ItemType Directory -Force -Path $artifactsDir | Out-Null
    $zipPath = Join-Path $artifactsDir $zipName
    $tempZip = "$zipPath.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        $archive = [System.IO.Compression.ZipFile]::Open($tempZip, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($item in $updatedFiles) {
                $sourcePath = Resolve-RepoRelativePath $item.path
                $entryName = $item.path -replace '\\', '/'
                [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive,
                    $sourcePath,
                    $entryName,
                    [System.IO.Compression.CompressionLevel]::NoCompression
                )
            }
        }
        finally {
            $archive.Dispose()
        }
        Move-Item -LiteralPath $tempZip -Destination $zipPath -Force
    }
    finally {
        if (Test-Path -LiteralPath $tempZip) {
            Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
        }
    }

    $updatedManifest = [pscustomobject]@{
        url = $targetUrl
        files = [object[]]$updatedFiles.ToArray()
    }
    $json = $updatedManifest | ConvertTo-Json -Depth 4
    [System.IO.File]::WriteAllText($manifestPath, $json + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))

    $sizeMb = (Get-Item -LiteralPath $zipPath).Length / 1MB
    Write-Output ("Packed {0} assets into {1} ({2:F2} MiB) and updated {3}." -f $updatedFiles.Count, $zipPath, $sizeMb, $manifestPath)
    Write-Output ("Upload {0} to the GitHub Release matching: {1}" -f $zipName, $targetUrl)
    return
}

$allMatch = $true
foreach ($entry in $manifest.files) {
    $destPath = Resolve-RepoRelativePath $entry.path
    if (!(Test-Path -LiteralPath $destPath -PathType Leaf)) {
        $allMatch = $false
        break
    }
    $actual = Get-Sha256Upper $destPath
    $expected = ([string]$entry.sha256).Trim().ToUpperInvariant()
    if ($actual -ne $expected) {
        $allMatch = $false
        break
    }
}

if ($allMatch) {
    Write-Output 'World assets are up to date.'
    return
}

New-Item -ItemType Directory -Force -Path $artifactsDir | Out-Null
$guid = [Guid]::NewGuid().ToString('N')
$tempZip = Join-Path $artifactsDir "sync-$guid.zip"
$extractDir = Join-Path $artifactsDir "sync-$guid"

try {
    Write-Output "Downloading world assets from $($manifest.url)..."
    $uri = [System.Uri]([string]$manifest.url)
    if ($uri.IsFile) {
        Copy-Item -LiteralPath $uri.LocalPath -Destination $tempZip -Force
    }
    else {
        $prevProgress = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try {
            if ($PSVersionTable.PSEdition -eq 'Desktop') {
                [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            }
            Invoke-WebRequest -Uri $uri.AbsoluteUri -OutFile $tempZip -UseBasicParsing
        }
        finally {
            $ProgressPreference = $prevProgress
        }
    }

    [System.IO.Compression.ZipFile]::ExtractToDirectory($tempZip, $extractDir)

    $verified = [System.Collections.Generic.List[object]]::new()
    foreach ($entry in $manifest.files) {
        $destPath = Resolve-RepoRelativePath $entry.path
        $rel = $entry.path -replace '/', [System.IO.Path]::DirectorySeparatorChar
        $extractedPath = Join-Path $extractDir $rel
        if (!(Test-Path -LiteralPath $extractedPath -PathType Leaf)) {
            throw "Downloaded archive does not contain '$($entry.path)'."
        }
        $actual = Get-Sha256Upper $extractedPath
        $expected = ([string]$entry.sha256).Trim().ToUpperInvariant()
        if ($actual -ne $expected) {
            throw "SHA-256 mismatch for '$($entry.path)': expected $expected, got $actual."
        }
        $verified.Add([pscustomobject]@{
            Source = $extractedPath
            Destination = $destPath
        })
    }

    foreach ($item in $verified) {
        $destDir = Split-Path -Parent $item.Destination
        if (!(Test-Path -LiteralPath $destDir)) {
            New-Item -ItemType Directory -Force -Path $destDir | Out-Null
        }
        Move-Item -LiteralPath $item.Source -Destination $item.Destination -Force
    }

    Write-Output "Synced $($verified.Count) world assets."
}
finally {
    if (Test-Path -LiteralPath $tempZip) {
        Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $extractDir) {
        Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
