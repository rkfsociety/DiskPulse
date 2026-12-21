param([Parameter(Mandatory)][string]$Product, [Parameter(Mandatory)][string]$AppId,
      [Parameter(Mandatory)][string]$SetupPath, [Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Проверка разрешена только в изолированном Windows runner GitHub Actions.'
}
$root = Split-Path -Parent $PSScriptRoot
$props = Join-Path $root 'Directory.Build.props'
if (!(Test-Path $props)) { $props = Join-Path $root 'src/Directory.Build.props' }
[xml]$project = Get-Content $props -Raw
$Version = $project.SelectSingleNode('//Version').InnerText
$tag = & gh release view --repo "rkfsociety/$Product" --json tagName --jq '.tagName'
if ($LASTEXITCODE -ne 0 -or $tag -notmatch '^v\d+\.\d+\.\d+$') { throw 'Не удалось определить предыдущий релиз.' }
$PreviousVersion = $tag.Substring(1)
if ([version]$Version -le [version]$PreviousVersion) { throw 'Версия не повышена.' }
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
if (Test-Path $key) { throw 'Приложение уже зарегистрировано.' }
$work = Join-Path ([IO.Path]::GetTempPath()) ($Product + '-lifecycle-' + [Guid]::NewGuid().ToString('N'))
$directory = Join-Path $work 'Custom install path'
[IO.Directory]::CreateDirectory($work) | Out-Null
$setupName = [IO.Path]::GetFileName($SetupPath)
function Invoke-Installer([string]$file, [string[]]$arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($file)
    $info.UseShellExecute = $false
    $info.Arguments = ($arguments | ForEach-Object {
        if ($_.StartsWith('/DIR=')) { '/DIR="' + $_.Substring(5) + '"' } else { $_ }
    }) -join ' '
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(180000)) { $process.Kill($true); throw 'Тайм-аут установки.' }
        if ($process.ExitCode -ne 0) { throw "Код установки $($process.ExitCode)." }
    } finally { $process.Dispose() }
}
function Assert-Registration([string]$expected) {
    $entry = Get-ItemProperty -LiteralPath $key
    $uninstaller = ([string]$entry.UninstallString).Trim('"')
    if ($entry.DisplayVersion -ne $expected -or
        ![string]::Equals([IO.Path]::GetDirectoryName($uninstaller), $directory, [StringComparison]::OrdinalIgnoreCase) -or
        !(Test-Path -LiteralPath $uninstaller -PathType Leaf) -or !(Test-Path (Join-Path $directory $Executable))) {
        throw "Некорректная регистрация $Product $expected."
    }
    $entries = @(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall',
        'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' |
        ForEach-Object { Get-ItemProperty -LiteralPath $_.PSPath } | Where-Object DisplayName -EQ $Product)
    if ($entries.Count -ne 1) { throw "Найдено записей $Product — $($entries.Count)." }
    Write-Host "$Product DisplayVersion=$($entry.DisplayVersion); UninstallString=$uninstaller"
}
try {
    & gh release download "v$PreviousVersion" --repo "rkfsociety/$Product" --pattern $setupName --pattern '*.sha256' --pattern 'SHA256SUMS.txt' --dir $work
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось получить предыдущий установщик.' }
    $old = Join-Path $work $setupName
    if (Test-Path "$old.sha256") { $hash = ((Get-Content "$old.sha256" -Raw).Trim() -split '\s+')[0] }
    else {
        $line = Get-Content (Join-Path $work 'SHA256SUMS.txt') | Where-Object { $_ -match ('\s+\*?' + [regex]::Escape($setupName) + '$') }
        $hash = ($line -split '\s+')[0]
    }
    if ($hash -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash $old).Hash -ne $hash) { throw 'Ошибка SHA-256.' }
    $args = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOICONS',"/DIR=$directory")
    Invoke-Installer $old $args
    Assert-Registration $PreviousVersion
    $sentinel = Join-Path $directory 'user-data-sentinel.txt'
    [IO.File]::WriteAllText($sentinel, 'preserve')
    Invoke-Installer (Resolve-Path $SetupPath).Path $args
    Assert-Registration $Version
    Invoke-Installer (Resolve-Path $SetupPath).Path $args
    Assert-Registration $Version
    $invalid = Join-Path $work 'invalid.exe'
    [IO.File]::WriteAllText($invalid, 'invalid installer')
    $failed = $false
    try { Invoke-Installer $invalid $args } catch { $failed = $true }
    if (!$failed) { throw 'Повреждённый установщик неожиданно запущен.' }
    Assert-Registration $Version
    $signature = Get-AuthenticodeSignature -FilePath (Resolve-Path $SetupPath).Path
    Write-Host "Authenticode $Product — $($signature.Status)"
    if ([IO.File]::ReadAllText($sentinel) -ne 'preserve') { throw 'Данные изменились.' }
    # Повторный запуск предыдущего установщика проверяет восстановление регистрации.
    Invoke-Installer $old $args
    Assert-Registration $PreviousVersion
    Invoke-Installer (Resolve-Path $SetupPath).Path $args
    Assert-Registration $Version
    $uninstaller = ((Get-ItemProperty $key).UninstallString).Trim('"')
    Invoke-Installer $uninstaller @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
    if ((Test-Path $key) -or !(Test-Path $sentinel)) { throw 'Удаление нарушило контракт.' }
} finally {
    if (Test-Path $key) {
        $uninstaller = ((Get-ItemProperty $key).UninstallString).Trim('"')
        if ([string]::Equals([IO.Path]::GetDirectoryName($uninstaller), $directory, [StringComparison]::OrdinalIgnoreCase)) {
            Invoke-Installer $uninstaller @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
        }
    }
    if (!(Test-Path $key) -and [IO.Path]::GetDirectoryName($work) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($work) -match ('^' + $Product + '-lifecycle-[a-f0-9]{32}$')) {
        [IO.Directory]::Delete($work, $true)
    }
}
