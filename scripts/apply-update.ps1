param(
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$TargetPath,
    [Parameter(Mandatory = $true)][string]$AppHash,
    [Parameter(Mandatory = $true)][string]$HelperHash,
    [Parameter(Mandatory = $true)][string]$ShortcutPath,
    [Parameter(Mandatory = $true)][string]$FallbackPath,
    [Parameter(Mandatory = $true)][string]$FailureMarkerPath,
    [Parameter(Mandatory = $true)][string]$LogPath
)

$ErrorActionPreference = 'Stop'
$targetDirectory = Split-Path -Parent $TargetPath
$transaction = Join-Path $targetDirectory ('.update-' + [Guid]::NewGuid().ToString('N'))
$names = @('DiskPulse.exe', 'DiskPulse.Helper.exe')
$hashes = @($AppHash, $HelperHash)
$originals = @{}
$prepared = $false
$committed = $false
$mutex = [System.Threading.Mutex]::new($false, 'Local\DiskPulsePortableUpdate')
$locked = $false

try {
    try { $locked = $mutex.WaitOne(0) }
    catch [System.Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Другое обновление DiskPulse уже выполняется.' }
    $parent = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -ne $parent) { $parent.WaitForExit() }
    $sourceDirectory = Split-Path -Parent $PackagePath
    [System.IO.Directory]::CreateDirectory($transaction) | Out-Null
    foreach ($index in 0..1) {
        $name = $names[$index]
        $source = Join-Path $sourceDirectory $name
        $target = Join-Path $targetDirectory $name
        $copy = Join-Path $transaction $name
        [System.IO.File]::Copy($source, $copy)
        if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $hashes[$index]) {
            throw "Контрольная сумма $name не совпадает."
        }
        $originals[$name] = [System.IO.File]::Exists($target)
        if ($originals[$name]) {
            [System.IO.File]::Copy($target, (Join-Path $transaction ($name + '.previous')))
        }
    }
    [System.IO.File]::WriteAllText((Join-Path $transaction 'originals.json'), ($originals | ConvertTo-Json))
    $prepared = $true
    foreach ($index in 0..1) {
        $name = $names[$index]
        $target = Join-Path $targetDirectory $name
        $source = Join-Path $transaction $name
        if ([System.IO.File]::Exists($target)) {
            [System.IO.File]::Replace($source, $target, [System.Management.Automation.Language.NullString]::Value)
        }
        else { [System.IO.File]::Move($source, $target) }
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hashes[$index]) {
            throw "Не удалось проверить установленный $name."
        }
    }
    [System.IO.Directory]::CreateDirectory((Split-Path -Parent $ShortcutPath)) | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($ShortcutPath)
        $shortcut.TargetPath = $TargetPath
        $shortcut.WorkingDirectory = $targetDirectory
        $shortcut.IconLocation = "$TargetPath,0"
        $shortcut.Save()
    }
    finally { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
    $process = Start-Process -FilePath $TargetPath -PassThru
    if ($process.WaitForExit(3000)) { throw 'Новая версия завершилась сразу после запуска.' }
    $committed = $true
}
catch {
    $installError = $_.Exception.Message
    $restored = $true
    if ($prepared) {
        foreach ($name in $names) {
            try {
                $target = Join-Path $targetDirectory $name
                if ($originals[$name]) {
                    [System.IO.File]::Copy((Join-Path $transaction ($name + '.previous')), $target, $true)
                }
                elseif ([System.IO.File]::Exists($target)) { [System.IO.File]::Delete($target) }
            }
            catch {
                $restored = $false
                $installError += "; ошибка восстановления $name : $($_.Exception.Message)"
            }
        }
    }
    try {
        [System.IO.Directory]::CreateDirectory((Split-Path -Parent $FailureMarkerPath)) | Out-Null
        [System.IO.File]::WriteAllText($FailureMarkerPath, "Не удалось установить DiskPulse: $installError")
    }
    catch { [Console]::Error.WriteLine($_.Exception.Message) }
    $launchPath = if ($restored -and (Test-Path -LiteralPath $TargetPath -PathType Leaf)) { $TargetPath } else { $FallbackPath }
    if ($locked -and ($restored -or $FallbackPath -ne $TargetPath) -and (Test-Path -LiteralPath $launchPath -PathType Leaf)) {
        try { Start-Process -FilePath $launchPath | Out-Null }
        catch { [Console]::Error.WriteLine($_.Exception.Message) }
    }
}
finally {
    # Preserve the recovery files if installation or rollback failed.
    if ($committed) {
        foreach ($name in @('DiskPulse.exe', 'DiskPulse.Helper.exe', 'DiskPulse.exe.previous', 'DiskPulse.Helper.exe.previous', 'originals.json')) {
            $file = Join-Path $transaction $name
            if ([System.IO.File]::Exists($file)) { [System.IO.File]::Delete($file) }
        }
        [System.IO.Directory]::Delete($transaction, $false)
    }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
