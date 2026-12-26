param(
    [string]$Version = '1.0.0'
)
$ErrorActionPreference = 'Stop'

# Контрольная сумма закреплена независимо от сервера и локального кэша.
# Разрешены только оригинальные пакеты PCPulse, сохранённые в точном Git-коммите.
switch -CaseSensitive ($Version) {
    '1.0.0' { $expected = '340e85e56fd8090155646d4ab5567278d0d62947697d97ce992e578d8c9abb2d'; $size = 11878 }
    '1.0.1' { $expected = '92bacd699844a86055be9d1526f2fb16673d72deec209fe3454b61643943981d'; $size = 11879 }
    default { throw "Неподдерживаемая версия PCPulse.Contracts: $Version" }
}

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$packagesDir = Join-Path $root '.packages/contracts'
New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null
$packageFile = "PCPulse.Contracts.$Version.nupkg"
$destination = Join-Path $packagesDir $packageFile
$url = "https://raw.githubusercontent.com/rkfsociety/PCPulse/40b4655fdd4b3d38ce4d9733db23c65eaf7c46a4/contracts/packages/$packageFile"

function Test-PackageChecksum([string]$path) {
    return (Test-Path -LiteralPath $path -PathType Leaf) -and
        (Get-Item -LiteralPath $path).Length -eq $size -and
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ieq $expected
}

if (Test-Path -LiteralPath $destination) {
    $entry = Get-Item -LiteralPath $destination -Force
    if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Некорректный путь к локальному пакету PCPulse.Contracts.'
    }
}
if (Test-PackageChecksum $destination) {
    Write-Host "PCPulse.Contracts $Version уже проверен: $destination"
    exit 0
}

# Загружаем в уникальный файл в том же каталоге, не затрагивая существующий пакет.
# Публикация в локальный кэш только после проверки размера и SHA-256.
$temp = "$destination.$([Guid]::NewGuid().ToString('N')).tmp"
$owned = $false
try {
    [IO.File]::Open($temp, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None).Dispose()
    $owned = $true
    Write-Host "Downloading $url ..."
    Invoke-WebRequest -Uri $url -OutFile $temp -UseBasicParsing -MaximumRedirection 0 -TimeoutSec 60
    if (!(Test-PackageChecksum $temp)) { throw "SHA-256 или размер не совпадает: $packageFile" }
    if ([IO.File]::Exists($destination)) {
        [IO.File]::Replace($temp, $destination, [NullString]::Value)
    } else {
        [IO.File]::Move($temp, $destination)
    }
} finally {
    if ($owned -and [IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
}

if (!(Test-PackageChecksum $destination)) { throw "Локальный пакет не прошёл контрольную проверку: $packageFile" }
Write-Host "Verified $packageFile in $packagesDir."
