# ACE_std voicebank manager (PowerShell 5.1 compatible, ASCII-only).
#
# The voicebanks are separate TuneLab `voicebank` resource packages. TuneLab's own
# Extensions page can install/uninstall them one by one; this helper does the same
# from a folder of `acestd-voicebank-*.tlx` files, including "all".
#
# Installing/uninstalling is applied by TuneLab; RESTART TuneLab afterwards so the
# ACE_std engine re-scans the installed resource packages and refreshes its sources.
#
# Examples:
#   .\manage-voicebanks.ps1 -Action list
#   .\manage-voicebanks.ps1 -Action install -Bank all
#   .\manage-voicebanks.ps1 -Action install -Bank utai,miao
#   .\manage-voicebanks.ps1 -Action uninstall -Bank miao
[CmdletBinding()]
param(
    [ValidateSet("list", "install", "uninstall")]
    [string]$Action = "list",
    [string]$Bank = "all",
    [string]$PackDir = (Join-Path $PSScriptRoot "..\artifacts\voicebanks"),
    [string]$TuneLabDir = "J:\TuneLab",
    [string]$DataDir = ""
)

$ErrorActionPreference = "Stop"
$cli = Join-Path $TuneLabDir "TuneLab.Cli.exe"
if (-not (Test-Path $cli)) { throw "TuneLab.Cli.exe not found at $cli" }
if ($DataDir) { $env:TUNELAB_DATA_DIR = $DataDir }

$known = @("utai", "kula", "acfun", "chuci", "huolian", "lioy", "miao",
           "qixuan", "tarara", "xiaojiuxian", "yishiqi", "yunhao")

function Get-Ids([string]$value) {
    if ($value -eq "all") { return $known }
    return $value.Split(",") | ForEach-Object { $_.Trim() } | Where-Object { $_ }
}

switch ($Action) {
    "list" {
        & $cli extension list
        Write-Host ""
        Write-Host "ACE_std voicebank packs found in $PackDir :"
        if (Test-Path $PackDir) {
            Get-ChildItem $PackDir -Filter "acestd-voicebank-*.tlx" |
                ForEach-Object { Write-Host ("  {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB)) }
        }
        Write-Host ""
        Write-Host "Install with: manage-voicebanks.ps1 -Action install -Bank all"
        Write-Host "Restart TuneLab after install/uninstall to refresh ACE_std sources."
    }
    "install" {
        $ids = Get-Ids $Bank
        foreach ($id in $ids) {
            $tlx = Join-Path $PackDir "acestd-voicebank-$id.tlx"
            if (-not (Test-Path $tlx)) { throw "missing pack: $tlx" }
            Write-Host "installing $id ..."
            & $cli extension install --path $tlx --yes
            if ($LASTEXITCODE -ne 0) { throw "install failed: $id" }
        }
        Write-Host "Done. Restart TuneLab to refresh the ACE_std source list."
    }
    "uninstall" {
        $ids = Get-Ids $Bank
        foreach ($id in $ids) {
            $packageId = "com.acemobile.acestd.voicebank.$id"
            Write-Host "marking $id for uninstall ($packageId) ..."
            & $cli extension uninstall --packageId $packageId --yes
            if ($LASTEXITCODE -ne 0) { throw "uninstall failed: $id" }
        }
        Write-Host "Done (removed when TuneLab closes normally). Restart TuneLab afterwards."
    }
}
