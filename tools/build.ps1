# Packages the TuneLab plugin into artifacts/package (the package root holds manifest.json).
# ASCII-only: Windows PowerShell 5.1 reads BOM-less .ps1 files with the ANSI code page.
[CmdletBinding()]
param(
    [string]$TuneLabDir = $env:TUNELAB_DIR,
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$Rid
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot

if (-not $Rid) {
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
    $a = switch ($arch) { 'X64' { 'x64' } 'Arm64' { 'arm64' } default { 'x86' } }
    if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
            [System.Runtime.InteropServices.OSPlatform]::Windows)) { $Rid = "win-$a" }
    elseif ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
            [System.Runtime.InteropServices.OSPlatform]::OSX)) { $Rid = "osx-$a" }
    else { $Rid = "linux-$a" }
}

if (-not $TuneLabDir) {
    $candidates = @()
    if ($env:ProgramFiles) { $candidates += (Join-Path $env:ProgramFiles "TuneLab") }
    if (${env:ProgramFiles(x86)}) { $candidates += (Join-Path ${env:ProgramFiles(x86)} "TuneLab") }
    if (Test-Path "J:\TuneLab\TuneLab.SDK.dll") { $candidates += "J:\TuneLab" }
    foreach ($candidate in $candidates) {
        if (Test-Path (Join-Path $candidate "TuneLab.SDK.dll")) { $TuneLabDir = $candidate; break }
    }
}
if (-not $TuneLabDir) { throw "TuneLab not found. Pass -TuneLabDir <install dir> or set TUNELAB_DIR." }
if (-not (Test-Path (Join-Path $TuneLabDir "TuneLab.SDK.dll"))) { throw "No TuneLab.SDK.dll under '$TuneLabDir'." }

$project = Join-Path $repo "src\AceStd\AceStd.csproj"
$package = Join-Path $repo "artifacts\package"
Write-Host "TuneLabDir = $TuneLabDir"
Write-Host "Rid        = $Rid"
Write-Host "package    = $package"

if (Test-Path $package) { Remove-Item $package -Recurse -Force }
& dotnet build $project -c $Configuration -p:TuneLabDir="$TuneLabDir" --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

# Without a RuntimeIdentifier, dotnet stages every RID's native assets under runtimes/.
# Keep this platform's and flatten them next to the managed assembly (the ALC loads from there).
$stagedRuntimes = Join-Path $package "runtimes"
if (Test-Path $stagedRuntimes) {
    $native = Join-Path (Join-Path $stagedRuntimes $Rid) "native"
    if (-not (Test-Path $native)) {
        $native = Get-ChildItem $stagedRuntimes -Recurse -Directory -Filter "native" |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if ($native -and (Test-Path $native)) {
        Get-ChildItem $native -File | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $package $_.Name) -Force
        }
    }
    Remove-Item $stagedRuntimes -Recurse -Force
}

# Windows DirectML needs DirectML.dll; NuGet may omit it or ship the debug build.
if ($Rid -like "win-*") {
    $dml = Join-Path $package "DirectML.dll"
    if (-not (Test-Path $dml)) {
        $nupkg = Join-Path $env:TEMP "Microsoft.AI.DirectML.1.15.4.nupkg"
        if (-not (Test-Path $nupkg)) {
            Invoke-WebRequest -Uri "https://www.nuget.org/api/v2/package/Microsoft.AI.DirectML/1.15.4" -OutFile $nupkg -UseBasicParsing
        }
        $dir = Join-Path $env:TEMP "Microsoft.AI.DirectML.1.15.4"
        if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($nupkg, $dir)
        $candidates = @(
            (Join-Path $dir "bin\x64-win\DirectML.dll"),
            (Join-Path $dir "bin\x64\DirectML.dll")
        ) | Where-Object { Test-Path $_ }
        if ($candidates.Count -gt 0) {
            Copy-Item $candidates[0] $dml -Force
            Write-Host "DirectML.dll <- $($candidates[0])"
        }
        else { Write-Warning "DirectML.dll not found in Microsoft.AI.DirectML package" }
    }
}

Get-ChildItem $package -Filter "*.pdb" -File -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $package -Filter "DirectML.Debug.*" -File -ErrorAction SilentlyContinue | Remove-Item -Force

# Per-RID manifest.platforms (one tlx per platform).
$manifestPath = Join-Path $package "manifest.json"
$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$manifest.extensions[0].platforms = @($Rid)
$json = $manifest | ConvertTo-Json -Depth 12
[System.IO.File]::WriteAllText($manifestPath, $json, (New-Object System.Text.UTF8Encoding($false)))

$required = @("manifest.json", "AceStd.dll", "g2p/pinyin_table.txt", "g2p/pinyin_phones.txt",
              "models/vocoder/vocoder.yaml", "models/hnsep/hnsep.yaml")
foreach ($rel in $required) {
    if (-not (Test-Path (Join-Path $package $rel))) { throw "package is missing $rel" }
}

Write-Host ""
Write-Host "package: $package"
Get-ChildItem $package -File | Sort-Object Name | ForEach-Object { "  {0,-36} {1,12:N0}" -f $_.Name, $_.Length }
