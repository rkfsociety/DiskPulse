param([string]$Product, [string]$AppId, [string]$SetupName, [string]$Executable,
      [string]$Version, [int]$ParentId, [string]$TargetDirectory)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($Product -notin @('PCPulse','MemPulse','DiskPulse','NetPulse') -or
    $Version -notmatch '^\d+\.\d+\.\d+$' -or $SetupName -notmatch '^[A-Za-z]+-Setup(-x64)?\.exe$' -or
    $Executable -notmatch '^[A-Za-z.]+\.exe$' -or $AppId -notmatch '^[A-F0-9-]{36}$') { throw 'Некорректные параметры.' }
$target = [IO.Path]::GetFullPath($TargetDirectory).TrimEnd('\')
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$work = Join-Path ([IO.Path]::GetTempPath()) ($Product + '-setup-' + [Guid]::NewGuid().ToString('N'))
$logs = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ($Product + '\Logs')
[IO.Directory]::CreateDirectory($logs) | Out-Null
function Write-UpdateLog([string]$message) {
    [IO.File]::AppendAllText((Join-Path $logs 'installed-update.log'), "[$([DateTime]::UtcNow.ToString('o'))] $message`r`n")
}
function Get-Registration {
    $entry = Get-ItemProperty -LiteralPath $key
    $uninstaller = ([string]$entry.UninstallString).Trim('"')
    if (![IO.Path]::IsPathFullyQualified($uninstaller) -or
        ![string]::Equals([IO.Path]::GetDirectoryName($uninstaller), $target, [StringComparison]::OrdinalIgnoreCase) -or
        ![IO.File]::Exists($uninstaller) -or [IO.Path]::GetFileName($uninstaller) -notmatch '^unins\d+\.exe$') {
        throw 'Регистрация деинсталлятора не соответствует каталогу.'
    }
    return $entry
}
function Save-VerifiedSetup([string]$releaseVersion, [string]$destination) {
    $headers = @{ 'User-Agent' = 'PulseFam-InstalledUpdater'; Accept = 'application/vnd.github+json' }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/rkfsociety/$Product/releases/tags/v$releaseVersion" -Headers $headers -TimeoutSec 60
    $asset = @($release.assets | Where-Object name -CEQ $SetupName)
    $url = "https://github.com/rkfsociety/$Product/releases/download/v$releaseVersion/$SetupName"
    if ($release.tag_name -cne "v$releaseVersion" -or $asset.Count -ne 1 -or $asset[0].browser_download_url -cne $url -or $asset[0].size -gt 536870912) { throw 'Некорректный установщик релиза.' }
    $digest = [string]$asset[0].digest
    if ($digest -match '^sha256:([a-fA-F0-9]{64})$') { $hash = $Matches[1] }
    else {
        $sumName = $SetupName + '.sha256'
        $sums = @($release.assets | Where-Object name -CEQ $sumName)
        if ($sums.Count -ne 1) {
            $sumName = 'SHA256SUMS.txt'
            $sums = @($release.assets | Where-Object name -CEQ $sumName)
        }
        $sumUrl = "https://github.com/rkfsociety/$Product/releases/download/v$releaseVersion/$sumName"
        if ($sums.Count -ne 1 -or $sums[0].browser_download_url -cne $sumUrl) { throw 'Нет контрольной суммы.' }
        $content = (Invoke-WebRequest -UseBasicParsing -Uri $sumUrl -TimeoutSec 60).Content
        $lines = @($content -split "`n" | Where-Object { $_ -match ('^([a-fA-F0-9]{64})(?:\s+\*?' + [regex]::Escape($SetupName) + ')?\s*$') })
        if ($lines.Count -ne 1) { throw 'Некорректная контрольная сумма.' }
        $hash = ($lines[0] -split '\s+')[0]
    }
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $destination -TimeoutSec 300
    if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $hash) { throw 'Ошибка SHA-256.' }
}
function Invoke-Setup([string]$file) {
    $info = [Diagnostics.ProcessStartInfo]::new($file)
    $info.UseShellExecute = $false
    $info.Arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="' + $target + '"'
    $process = [Diagnostics.Process]::Start($info)
    $script:setupRunning = $true
    try {
        if (!$process.WaitForExit(180000)) {
            & taskkill.exe /PID $process.Id /T /F | Out-Null
            if ($LASTEXITCODE -ne 0 -or !$process.WaitForExit(10000)) { throw 'Установщик продолжает работать.' }
            $script:setupRunning = $false
            throw 'Истекло время установки.'
        }
        $script:setupRunning = $false
        if ($process.ExitCode -ne 0) { throw "Код установки $($process.ExitCode)." }
    } finally { $process.Dispose() }
}
$started = $false
$child = $null
$setupRunning = $false
$parentExited = $false
$mutex = [Threading.Mutex]::new($false, "Local\PulseFam-Inno-$Product")
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Обновление уже выполняется.' }
    $parent = Get-Process -Id $ParentId -ErrorAction SilentlyContinue
    if ($parent -and !$parent.WaitForExit(60000)) { throw 'Приложение не завершилось.' }
    $parentExited = $true
    $previous = [string](Get-Registration).DisplayVersion
    if ($previous -notmatch '^\d+\.\d+\.\d+$' -or [version]$Version -le [version]$previous) { throw 'Некорректная версия обновления.' }
    [IO.Directory]::CreateDirectory($work) | Out-Null
    $oldSetup = Join-Path $work 'previous.exe'
    $newSetup = Join-Path $work 'new.exe'
    Save-VerifiedSetup $previous $oldSetup
    Save-VerifiedSetup $Version $newSetup
    $started = $true
    Invoke-Setup $newSetup
    if ((Get-Registration).DisplayVersion -ne $Version) { throw 'Версия регистрации не обновилась.' }
    $child = Start-Process -FilePath (Join-Path $target $Executable) -PassThru
    if ($child.WaitForExit(10000)) { throw 'Новая версия завершилась при запуске.' }
    Write-UpdateLog "Обновление $previous -> $Version завершено."
} catch {
    Write-UpdateLog "Ошибка: $($_.Exception.Message)"
    if ($started -and !$setupRunning) {
        try {
            if ($child -and !$child.HasExited) { $child.Kill(); $child.WaitForExit(10000) | Out-Null }
            Invoke-Setup $oldSetup
            if ((Get-Registration).DisplayVersion -ne $previous) { throw 'Версия регистрации не восстановлена.' }
            Write-UpdateLog "Восстановлена версия $previous."
        } catch { Write-UpdateLog "Ошибка восстановления: $($_.Exception.Message)" }
    }
    if ($parentExited -and !$setupRunning -and [IO.File]::Exists((Join-Path $target $Executable))) {
        try { Start-Process -FilePath (Join-Path $target $Executable) } catch { Write-UpdateLog "Ошибка запуска: $($_.Exception.Message)" }
    }
    exit 1
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
    if (!$setupRunning -and [IO.Directory]::Exists($work)) { [IO.Directory]::Delete($work, $true) }
    $helper = [IO.Path]::GetDirectoryName($PSCommandPath)
    if ([IO.Path]::GetDirectoryName($helper) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($helper) -match ('^' + $Product + '-updater-[a-f0-9]{32}$')) {
        [IO.Directory]::Delete($helper, $true)
    }
}
