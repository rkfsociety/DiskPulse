param(
    [int]$ProcessId,
    [string]$PackagePath,
    [Parameter(Mandatory)][string]$TargetPath,
    [string]$AppHash,
    [string]$HelperHash,
    [string]$FailureMarkerPath,
    [string]$ShortcutPath,
    [Parameter(Mandatory)][string]$LogPath,
    [switch]$Recover,
    [switch]$CleanupScript
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $TargetPath
$transaction = Join-Path $root '.diskpulse-update'
$journal = Join-Path $transaction 'originals.json'
$ack = Join-Path $transaction 'healthy'
$childRecord = Join-Path $transaction 'child.json'
$names = @('DiskPulse.exe', 'DiskPulse.Helper.exe')
$lock = $null
$child = $null
function Write-Log([string]$message) {
    try {
        [IO.Directory]::CreateDirectory((Split-Path -Parent $LogPath)) | Out-Null
        [IO.File]::AppendAllText($LogPath, "[$([DateTime]::UtcNow.ToString('o'))] [updater] $message`r`n")
    } catch { [Console]::Error.WriteLine($_.Exception.Message) }
}
function Assert-PlainPath([string]$path) {
    for ($p = [IO.Path]::GetFullPath($path); $p; $p = [IO.Path]::GetDirectoryName($p)) {
        if ((Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Обнаружена ссылка в пути обновления.'
        }
    }
}
function Clear-Transaction {
    foreach ($name in $names) {
        foreach ($suffix in @('', '.previous', '.restore')) {
            $p = Join-Path $transaction ($name + $suffix)
            if (Test-Path -LiteralPath $p -PathType Leaf) { [IO.File]::Delete($p) }
        }
    }
    foreach ($p in @($ack, $childRecord, (Join-Path $transaction 'token'), $journal, "$journal.tmp")) {
        if (Test-Path -LiteralPath $p -PathType Leaf) { [IO.File]::Delete($p) }
    }
    if (Test-Path -LiteralPath $transaction) { [IO.Directory]::Delete($transaction, $false) }
}
function Restore-Previous {
    $state = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    foreach ($name in $names) {
        $target = Join-Path $root $name
        $entry = $state.PSObject.Properties[$name]
        if ($null -eq $entry) { throw 'Повреждён журнал обновления.' }
        if ($entry.Value) {
            $backup = Join-Path $transaction ($name + '.previous')
            if (!(Test-Path -LiteralPath $backup -PathType Leaf)) { throw "Нет копии $name." }
            $temp = Join-Path $transaction ($name + '.restore')
            [IO.File]::Copy($backup, $temp, $true)
            if ([IO.File]::Exists($target)) { [IO.File]::Replace($temp, $target, [System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($temp, $target) }
        } elseif ([IO.File]::Exists($target)) { [IO.File]::Delete($target) }
    }
    Write-Log 'Предыдущая версия восстановлена.'
}
function Start-Target([string]$token) {
    $info = [Diagnostics.ProcessStartInfo]::new($TargetPath)
    $info.UseShellExecute = $false
    if ($token) { $info.Arguments = "--update-ack $token" }
    return [Diagnostics.Process]::Start($info)
}
function Stop-RecordedChild {
    if (![IO.File]::Exists($childRecord)) { return }
    $record = Get-Content -LiteralPath $childRecord -Raw | ConvertFrom-Json
    $process = Get-Process -Id $record.Id -ErrorAction SilentlyContinue
    if ($process -and $process.Path -eq $TargetPath -and $process.StartTime.ToUniversalTime().Ticks.ToString() -eq $record.StartTicks) {
        $process.Kill()
        if (!$process.WaitForExit(10000)) { throw 'Не удалось остановить новую версию.' }
    }
}
try {
    Assert-PlainPath $root
    Assert-PlainPath $transaction
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))).Replace('-', '') }
    finally { $sha.Dispose() }
    $lock = [Threading.Mutex]::new($false, "Local\DiskPulseUpdate-$key")
    try { $acquired = $lock.WaitOne(65000) } catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (!$acquired) { throw 'Другое обновление уже выполняется.' }
    if ($ProcessId -gt 0) {
        $parent = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
        if ($parent -and !$parent.WaitForExit(60000)) { throw 'Приложение не завершилось за 60 секунд.' }
    }
    if ($Recover) {
        if (!(Test-Path -LiteralPath $transaction)) { exit 0 }
        $tokenFile = Join-Path $transaction 'token'
        $confirmed = (Test-Path -LiteralPath $ack) -and (Test-Path -LiteralPath $tokenFile) -and
            [IO.File]::ReadAllText($ack) -eq [IO.File]::ReadAllText($tokenFile)
        if ((Test-Path -LiteralPath $journal) -and !$confirmed) { Stop-RecordedChild; Restore-Previous; Clear-Transaction; Start-Target '' | Out-Null }
        else { Clear-Transaction }
        exit 0
    }
    if (Test-Path -LiteralPath $transaction) { throw 'Есть незавершённое обновление.' }
    if ([IO.Path]::GetFileName($TargetPath) -cne $names[0]) { throw 'Некорректный путь приложения.' }
    [IO.Directory]::CreateDirectory($transaction) | Out-Null
    $state = @{}
    for ($i = 0; $i -lt 2; $i++) {
        $name = $names[$i]
        $source = Join-Path (Split-Path -Parent $PackagePath) $name
        $stage = Join-Path $transaction $name
        $target = Join-Path $root $name
        Assert-PlainPath $target
        [IO.File]::Copy($source, $stage)
        $expected = @($AppHash, $HelperHash)[$i]
        if ((Get-FileHash -LiteralPath $stage -Algorithm SHA256).Hash -ne $expected) { throw "Ошибка SHA256 $name." }
        $state[$name] = [IO.File]::Exists($target)
        if ($state[$name]) { [IO.File]::Copy($target, (Join-Path $transaction ($name + '.previous'))) }
    }
    [IO.File]::WriteAllText("$journal.tmp", ($state | ConvertTo-Json))
    [IO.File]::Move("$journal.tmp", $journal)
    for ($i = 0; $i -lt 2; $i++) {
        $target = Join-Path $root $names[$i]
        $stage = Join-Path $transaction $names[$i]
        if ([IO.File]::Exists($target)) { [IO.File]::Replace($stage, $target, [System.Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($stage, $target) }
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne @($AppHash, $HelperHash)[$i]) { throw "Ошибка проверки $target." }
    }
    $token = [Guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllText((Join-Path $transaction 'token'), $token)
    $child = Start-Target $token
    [IO.File]::WriteAllText($childRecord, (@{ Id = $child.Id; StartTicks = $child.StartTime.ToUniversalTime().Ticks.ToString() } | ConvertTo-Json))
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($child.HasExited) { throw 'Новая версия завершилась до подтверждения запуска.' }
        if ((Test-Path -LiteralPath $ack) -and [IO.File]::ReadAllText($ack) -eq $token) {
            [IO.File]::Delete($journal)
            Clear-Transaction
            if ($ShortcutPath) {
                try {
                    [IO.Directory]::CreateDirectory((Split-Path -Parent $ShortcutPath)) | Out-Null
                    $shell = New-Object -ComObject WScript.Shell
                    try {
                        $shortcut = $shell.CreateShortcut($ShortcutPath)
                        $shortcut.TargetPath = $TargetPath
                        $shortcut.WorkingDirectory = $root
                        $shortcut.Save()
                    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
                } catch { Write-Log "Не удалось создать ярлык: $($_.Exception.Message)" }
            }
            Write-Log 'Обновление подтверждено.'
            exit 0
        }
        Start-Sleep -Milliseconds 250
    }
    throw 'Истекло время подтверждения запуска.'
} catch {
    Write-Log "Ошибка обновления: $($_.Exception.Message)"
    if ($acquired -and !$Recover) {
        try {
            if ($child -and !$child.HasExited) {
                $child.Kill()
                if (!$child.WaitForExit(10000)) { throw 'Не удалось остановить новую версию.' }
            }
            if (Test-Path -LiteralPath $journal) { Restore-Previous }
            if (Test-Path -LiteralPath (Join-Path $transaction 'token')) { [IO.File]::Delete((Join-Path $transaction 'token')) }
            if (Test-Path -LiteralPath $transaction) { Clear-Transaction }
            if ([IO.File]::Exists($TargetPath)) { Start-Target '' | Out-Null }
            if ($FailureMarkerPath) {
                [IO.Directory]::CreateDirectory((Split-Path -Parent $FailureMarkerPath)) | Out-Null
                [IO.File]::WriteAllText($FailureMarkerPath, 'Обновление не удалось. Подробности в журнале.')
            }
        } catch { Write-Log "Восстановление не завершено: $($_.Exception.Message)" }
    }
    exit 1
} finally {
    if ($acquired) { $lock.ReleaseMutex() }; if ($lock) { $lock.Dispose() }
    if ($CleanupScript -and $PSCommandPath) { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue }
}
