param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
# Оба EXE получают версию из одного Directory.Build.props; Inno и portable
# не должны случайно собрать пакет из остатков двух разных публикаций.
$repoRoot = Split-Path -Parent $PSScriptRoot
$props = [xml](Get-Content -LiteralPath (Join-Path $repoRoot 'Directory.Build.props') -Raw)
$version = [string]$props.Project.PropertyGroup.Version
if ($version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw 'Некорректная версия DiskPulse.'
}
$expected = [version]$version
foreach ($name in @('DiskPulse.exe','DiskPulse.Helper.exe')) {
    $file = Join-Path $Directory $name
    if (![IO.File]::Exists($file) -or ([IO.File]::GetAttributes($file) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Отсутствует обычный файл пакета $name."
    }
    $actual = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    if ($actual.FileMajorPart -ne $expected.Major -or $actual.FileMinorPart -ne $expected.Minor -or
        $actual.FileBuildPart -ne $expected.Build) { throw "$name не соответствует версии $version." }
}
Write-Host "Подтверждена версия обоих EXE пакета DiskPulse: $version."
