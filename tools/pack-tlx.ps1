# Packs artifacts/package into a .tlx (a zip whose ROOT holds manifest.json).
# Entries are written manually so names use forward slashes and timestamps are fixed.
[CmdletBinding()]
param(
    [string]$Output,
    [string]$Package,
    [string]$Rid
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$package = if ($Package) { $Package } else { Join-Path (Join-Path $repo "artifacts") "package" }

if (-not (Test-Path (Join-Path $package "manifest.json"))) {
    throw "package has no manifest.json - run tools\build.ps1 first."
}
if (-not $Rid) {
    $manifest = Get-Content (Join-Path $package "manifest.json") -Raw -Encoding UTF8 | ConvertFrom-Json
    $Rid = $manifest.extensions[0].platforms[0]
}
if (-not $Output) {
    $Output = Join-Path (Join-Path $repo "artifacts") "acestd-$Rid.tlx"
}

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Output) | Out-Null
if (Test-Path $Output) { Remove-Item -LiteralPath $Output -Force }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = (Resolve-Path $package).Path.TrimEnd([char[]]('/', '\'))
$entries = 0
$zip = [System.IO.Compression.ZipFile]::Open($Output, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem $package -File -Recurse | Sort-Object FullName | ForEach-Object {
        $name = $_.FullName.Substring($root.Length + 1) -replace '\\', '/'
        $entry = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $stream = $entry.Open()
        try {
            $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
            $stream.Write($bytes, 0, $bytes.Length)
        }
        finally { $stream.Dispose() }
        $entries++
    }
}
finally { $zip.Dispose() }

$size = (Get-Item $Output).Length
Write-Host ("wrote {0}  ({1:N0} entries, {2:N0} bytes, {3:N1} MB)" -f $Output, $entries, $size, ($size / 1MB))
