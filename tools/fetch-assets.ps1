# Downloads the core runtime assets zip (g2p/models; voicebanks are separate packs) for CI into ./assets.
# Set ACESTD_ASSETS_URL to a zip whose root matches the package's assets/ layout.
[CmdletBinding()]
param(
    [string]$Url = $env:ACESTD_ASSETS_URL,
    [string]$Destination
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Destination)) { $Destination = Join-Path $repo "assets" }
if ([string]::IsNullOrWhiteSpace($Url)) {
    throw "ACESTD_ASSETS_URL is empty. Point it at a zip containing g2p/ and models/ (no banks)."
}

if (Test-Path $Destination) { Remove-Item -LiteralPath $Destination -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$zip = Join-Path ([IO.Path]::GetTempPath()) ("acestd-assets-" + [guid]::NewGuid().ToString("N") + ".zip")
Write-Host "downloading $Url"
Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
Expand-Archive -LiteralPath $zip -DestinationPath $Destination -Force
Remove-Item -LiteralPath $zip -Force

foreach ($required in @("g2p/pinyin_table.txt", "g2p/pinyin_phones.txt", "models/vocoder/vocoder.yaml",
                        "models/hnsep/hnsep.yaml")) {
    if (-not (Test-Path (Join-Path $Destination $required))) {
        throw "assets zip is missing $required"
    }
}
Write-Host "assets ready: $Destination"
