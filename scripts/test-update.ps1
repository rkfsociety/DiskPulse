$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('pulse-update-test-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$target = Join-Path $root 'DiskPulse.exe'
$helper = Join-Path $root 'DiskPulse.Helper.exe'
$transaction = Join-Path $root '.diskpulse-update'
$source = Join-Path $root 'source'
$script = Join-Path $PSScriptRoot 'apply-update.ps1'
try {
    [IO.Directory]::CreateDirectory($source) | Out-Null
    foreach ($name in @('DiskPulse.exe', 'DiskPulse.Helper.exe')) {
        [IO.File]::Copy("$env:WINDIR\System32\where.exe", (Join-Path $root $name))
        [IO.File]::Copy("$env:WINDIR\System32\hostname.exe", (Join-Path $source $name))
    }
    $original = (Get-FileHash $target).Hash
    $helperOriginal = (Get-FileHash $helper).Hash
    $appHash = (Get-FileHash (Join-Path $source 'DiskPulse.exe')).Hash
    $helperHash = (Get-FileHash (Join-Path $source 'DiskPulse.Helper.exe')).Hash
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script -TargetPath $target -PackagePath (Join-Path $source 'DiskPulse.exe') -AppHash $appHash -HelperHash $helperHash -LogPath (Join-Path $root 'log') 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0 -or (Get-FileHash $target).Hash -ne $original -or
        (Get-FileHash $helper).Hash -ne $helperOriginal -or (Test-Path $transaction)) { throw 'Откат не выполнен.' }
    [IO.Directory]::CreateDirectory($transaction) | Out-Null
    $state = @{}
    foreach ($name in @('DiskPulse.exe', 'DiskPulse.Helper.exe')) {
        [IO.File]::Copy((Join-Path $root $name), (Join-Path $transaction ($name + '.previous')))
        $state[$name] = $true
        [IO.File]::Copy((Join-Path $source $name), (Join-Path $root $name), $true)
    }
    [IO.File]::WriteAllText((Join-Path $transaction 'originals.json'), ($state | ConvertTo-Json))
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script -Recover -TargetPath $target -LogPath (Join-Path $root 'log') 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $target).Hash -ne $original -or
        (Get-FileHash $helper).Hash -ne $helperOriginal -or (Test-Path $transaction)) { throw 'Восстановление не выполнено.' }
    Write-Host 'Откат и восстановление проверены.'
} finally {
    if ([IO.Path]::GetFileName($root) -match '^pulse-update-test-[a-f0-9]{32}$' -and
        [IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        [IO.Directory]::Delete($root, $true)
    }
}
