param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$packagesDir = Join-Path $repoRoot ".packages/contracts"
New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null

$packageFile = "PCPulse.Contracts.$Version.nupkg"
$destination = Join-Path $packagesDir $packageFile
$expected = '340e85e56fd8090155646d4ab5567278d0d62947697d97ce992e578d8c9abb2d'
$tag = "v0.1.2"
if ($Version -ne '1.0.0') {
    $tag = "contracts-v$Version"
    $checksum = Invoke-RestMethod "https://github.com/rkfsociety/PCPulse/releases/download/$tag/$packageFile.sha256"
    if ($checksum -notmatch '^([0-9a-f]{64})\b') { throw "Invalid SHA-256 for $packageFile" }
    $expected = $Matches[1]
}
if ((Test-Path -LiteralPath $destination -PathType Leaf) -and
    (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -eq $expected) {
    Write-Host "PCPulse.Contracts $Version already present at $destination"
    exit 0
}

$url = "https://github.com/rkfsociety/PCPulse/releases/download/$tag/$packageFile"
Write-Host "Downloading $url ..."
$temp = "$destination.$PID.tmp"
try {
    Invoke-WebRequest -Uri $url -OutFile $temp -UseBasicParsing
    if ((Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash -ne $expected) {
        throw "SHA-256 verification failed for $packageFile."
    }
    Move-Item -LiteralPath $temp -Destination $destination -Force
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
}

Write-Host "Saved: $destination"
