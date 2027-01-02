param([ValidateSet('ArchiveSuccess','ArchiveRejectHealth')][string]$Scenario = 'ArchiveSuccess')
$ErrorActionPreference = 'Stop'
# Настоящий helper B из checkout, официальные A/B. A установлен вручную без
# rollback-кэша; это не доказывает обновление встроенным старым helper A.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'rkfsociety/DiskPulse' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
    throw 'Интеграционная проверка разрешена только в выделенном Windows runner DiskPulse.'
}
$Product = 'DiskPulse'
$AppId = 'B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37'
$SetupName = 'DiskPulse-Setup.exe'
$Executable = 'DiskPulse.exe'
$MaxSetupBytes = 536870912L
$rejectHealth = $Scenario -ceq 'ArchiveRejectHealth'
$previous = '0.1.40'
$version = '0.1.41'
$repoRoot = Split-Path -Parent $PSScriptRoot
$head = & git -C $repoRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать HEAD.' }
$tagCommit = & git -C $repoRoot rev-parse "refs/tags/v$version^{commit}"
if ($LASTEXITCODE -ne 0 -or $tagCommit -cne $head) { throw 'Checkout должен быть точным опубликованным коммитом B.' }
[xml]$props = [IO.File]::ReadAllText((Join-Path $repoRoot 'Directory.Build.props'))
if ([string]$props.Project.PropertyGroup.Version -cne $version) { throw 'Версия checkout отличается от B.' }
$metadata = & gh api "repos/rkfsociety/DiskPulse/releases/latest"
if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать latest B.' }
$release = $metadata | ConvertFrom-Json
$setup = @($release.assets | Where-Object name -CEQ $SetupName)
$sum = @($release.assets | Where-Object name -CEQ "$SetupName.sha256")
if ($release.tag_name -cne "v$version" -or $release.draft -ne $false -or $release.prerelease -ne $false -or
    $setup.Count -ne 1 -or $sum.Count -ne 1 -or
    $setup[0].digest -cnotmatch '^sha256:[a-f0-9]{64}$' -or $sum[0].digest -cnotmatch '^sha256:[a-f0-9]{64}$' -or
    $setup[0].size -lt 1 -or $setup[0].size -gt $MaxSetupBytes -or $sum[0].size -ne 64) { throw 'Некорректный официальный B.' }
$legacyPins = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'rollback-legacy-pins.json')))
$oldPin = $legacyPins.PSObject.Properties[$previous].Value
$fixtures = @{}
$fixtures[$previous] = @{ hash = [string]$oldPin.sha256; size = [long]$oldPin.size }
$fixtures[$version] = @{ hash = $setup[0].digest.Substring(7); size = [long]$setup[0].size; sidecarHash = $sum[0].digest.Substring(7) }
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$dataProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiskPulse'
$cleanerProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Cleaner'
$cacheRoot = Join-Path $dataProfile 'Updates\rollback-v1'
$logs = Join-Path $dataProfile 'Logs'
$helperPath = Join-Path $PSScriptRoot 'installed-update.ps1'
if (Test-Path -LiteralPath $key -ErrorAction Stop) { throw 'Runner уже имеет регистрацию DiskPulse.' }
if ([IO.Directory]::Exists($dataProfile) -or [IO.File]::Exists($dataProfile)) { throw 'Runner уже имеет профиль DiskPulse.' }
if ([IO.Directory]::Exists($cleanerProfile) -or [IO.File]::Exists($cleanerProfile)) { throw 'Runner уже имеет профиль Cleaner.' }
if (@(Get-Process -Name DiskPulse,DiskPulse.Helper -ErrorAction SilentlyContinue).Count -ne 0) { throw 'Runner уже имеет процесс DiskPulse.' }
$functionSets = @(
    @{path=$helperPath; names=@('Test-AbsoluteWindowsPath','Get-Registration','Get-Sha256','Test-StrictVersion','Assert-RegularPath',
        'Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson','New-SetupReceipt','Assert-SetupReceipt',
        'Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Write-CachePair','Save-VerifiedArchiveSetup','Save-VerifiedSetup',
        'Save-BoundedDownload','Read-ExactCachePair','Assert-NoPortableTransaction','Assert-InstalledFileVersion','Assert-InstalledVersion')},
    @{path=(Join-Path $PSScriptRoot 'test-installed-updater-integration.ps1'); names=@(
        'Assert-True','Get-PinnedSetup','Invoke-OwnedInstaller','Assert-OwnedProcess','Wait-OwnedWindow','Stop-OwnedProcess',
        'Assert-PinnedPair','Assert-ExactCacheInventory','Assert-PreservedData')}
)
foreach ($set in $functionSets) {
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($set.path, [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    foreach ($name in $set.names) {
        $function = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
        }, $false))
        if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
        Invoke-Expression $function[0].Extent.Text
    }
}
$runnerRoot = Open-SafeDirectory $env:RUNNER_TEMP $false
$work = Join-Path $runnerRoot ('diskpulse-archive-fixture-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { throw 'Каталог fixture уже существует.' }
Open-SafeDirectory $work $true | Out-Null
$target = Join-Path $work 'Custom install path'
$targetExe = Join-Path $target $Executable
$helper = $null
$settled = $false
try {
    $old = Join-Path $work 'archived-previous.exe'
    $receipt = Save-VerifiedArchiveSetup $previous $version $old
    Assert-True ($null -ne $receipt -and $receipt.sha256 -ceq $fixtures[$previous].hash -and
        $receipt.byteSize -eq $fixtures[$previous].size) 'Архив A не совпадает с закреплёнными официальными байтами.'
    $new = Get-PinnedSetup $version
    Invoke-OwnedInstaller $old ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR="' + $target + '"')
    Assert-InstalledVersion $previous
    $sentinel = Join-Path $target 'installed-helper-fixture-sentinel.txt'
    [IO.File]::WriteAllText($sentinel, 'preserve')
    Open-SafeDirectory $cleanerProfile $true | Out-Null
    $profileSentinel = Join-Path $cleanerProfile 'installed-helper-fixture-sentinel.txt'
    [IO.File]::WriteAllText($profileSentinel, 'preserve-profile')
    $settingsPath = Join-Path $cleanerProfile 'settings.json'
    $driveRoot = [IO.Path]::GetPathRoot($env:SystemRoot)
    [IO.File]::WriteAllText($settingsPath, (ConvertTo-Json -InputObject @($driveRoot) -Compress), [Text.UTF8Encoding]::new($false))
    $settingsHash = Get-Sha256 $settingsPath
    Assert-True (![IO.Directory]::Exists($cacheRoot) -and ![IO.File]::Exists($cacheRoot)) 'Ручная установка A неожиданно создала rollback-кэш.'
    # Helper B должен взять архив из целевого релиза, а не кэш или исторический tag.
    $app = Start-Process -FilePath $targetExe -PassThru
    try {
        Wait-OwnedWindow $app
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $helperPath + '"' +
            ' -Product DiskPulse -AppId ' + $AppId + ' -SetupName ' + $SetupName + ' -Executable ' + $Executable +
            ' -Version ' + $version + ' -ParentId ' + $app.Id + ' -TargetDirectory "' + $target + '" -SetupPath "' + $new + '"'
        $helper = Start-Process -FilePath $powershell -ArgumentList $arguments -WindowStyle Hidden -PassThru
        Stop-OwnedProcess $app
    } finally { $app.Dispose() }
    $nonce = $null
    $injected = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(300)
    while (!$helper.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        # Только один stage из свежего cacheRoot. Не удерживать transaction.json:
        # открытый дескриптор мог бы помешать атомарной замене фаз helper.
        $stages = @()
        if ([IO.Directory]::Exists($cacheRoot)) {
            $stages = @([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*'))
        }
        if ($stages.Count -gt 1) { throw 'В fixture более одной транзакции.' }
        if ($stages.Count -eq 1) {
            $stage = $stages[0]
            $name = [IO.Path]::GetFileName($stage)
            if ($name -cmatch '^\.stage-([a-f0-9]{32})$') {
                $observed = $Matches[1]
                if ($nonce -and $nonce -cne $observed) { throw 'Транзакция fixture изменилась.' }
                $nonce = $observed
                if ($rejectHealth -and !$injected -and
                    [IO.File]::Exists((Join-Path $stage 'transaction.json'))) {
                    # Не подделываем успех: намеренно неверный ACK до запуска UI.
                    # CreateNew не может перезаписать настоящее подтверждение.
                    Open-SafeDirectory $stage $false | Out-Null
                    $bad = Join-Path $stage 'healthy.json'
                    $stream = [IO.File]::Open($bad, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try {
                        $bytes = [Text.UTF8Encoding]::new($false).GetBytes('{"schema":1,"fixtureReject":true}')
                        $stream.Write($bytes, 0, $bytes.Length)
                        $stream.Flush($true)
                    } finally { $stream.Dispose() }
                    $injected = $true
                }
            } else { throw 'Некорректный каталог stage.' }
        }
        Start-Sleep -Milliseconds 50
    }
    Assert-True ($helper.HasExited) 'Helper fixture превысил ограниченное ожидание; состояние оставлено для runner.'
    $logPath = Join-Path $logs 'installed-update.log'
    Assert-RegularPath $logPath $false
    Assert-True (([IO.FileInfo]::new($logPath)).Length -le 131072) 'Некорректный объём журнала fixture.'
    $log = [IO.File]::ReadAllText($logPath)
    Write-Host $log
    Assert-True ($nonce -cmatch '^[a-f0-9]{32}$') 'Не наблюдался nonce реальной транзакции.'
    Assert-True ($log.Contains('Предыдущий установщик получен из точного архива целевого релиза и проверен.') -and
        !$log.Contains('Предыдущий установщик проверен из локального кэша.') -and
        !$log.Contains('Предыдущий установщик получен из официального релиза и проверен.')) 'Helper не использовал точный архив целевого выпуска.'
    Assert-PinnedPair $previous
    Assert-True ($log.Contains("Регистрация и файл подтверждены: $version.")) 'Не подтверждена реальная установка B.'
    Assert-PreservedData
    Assert-True (@([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*')).Count -eq 0) 'Транзакция не завершена штатно.'
    if (!$rejectHealth) {
        Assert-True ($helper.ExitCode -eq 0) 'Helper не завершил обновление.'
        Assert-InstalledVersion $version
        Assert-PinnedPair $version
        $pattern = 'Обновление ' + [regex]::Escape($previous) + ' -> ' + [regex]::Escape($version) + ' завершено, подтверждён новый процесс PID ([1-9][0-9]*)\.'
        $matchesFound = [regex]::Matches($log, $pattern)
        Assert-True ($matchesFound.Count -eq 1) 'Нет единственного подтверждения реального UI.'
        $childId = [int]$matchesFound[0].Groups[1].Value
        $child = Get-Process -Id $childId -ErrorAction Stop
        try {
            Wait-OwnedWindow $child
            $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId=$childId"
            Assert-True ([string]::Equals($processInfo.ExecutablePath, $targetExe, [StringComparison]::OrdinalIgnoreCase) -and
                $processInfo.CommandLine -match ('--installed-update-ack\s+"?' + [regex]::Escape($nonce) + '"?(?:\s|$)')) 'PID/nonce реального процесса не совпали.'
            Assert-True (![IO.File]::Exists((Join-Path $logs 'failed-update-version.txt'))) 'Неверный marker после успеха.'
            Stop-OwnedProcess $child
        } finally { $child.Dispose() }
        Assert-ExactCacheInventory @($previous,$version)
        Write-Host "Внешний helper B: A $previous -> B $version, окно/PID/nonce и rollback-кэш из точного архива подтверждены."
    } else {
        Assert-True ($injected -and $helper.ExitCode -eq 1 -and $log.Contains('Подтверждение запуска не относится к новому процессу.')) 'Fixture не доказал отказ health после установки.'
        Assert-InstalledVersion $previous
        Assert-True (![IO.Directory]::Exists((Join-Path $cacheRoot $version)) -and
            $log.Contains("Старая версия $previous восстановлена; процесс оставался жив 10 секунд (UI ACK недоступен).")) 'Неверный ACK не вызвал подтверждённый rollback.'
        $failure = Join-Path $logs 'failed-update-version.txt'
        Assert-RegularPath $failure $false
        Assert-True ([IO.File]::ReadAllText($failure) -ceq $version) 'Нет marker неуспешной версии.'
        $owned = @(Get-Process -Name DiskPulse -ErrorAction SilentlyContinue | Where-Object {
            [string]::Equals($_.Path, $targetExe, [StringComparison]::OrdinalIgnoreCase)
        })
        Assert-True ($owned.Count -eq 1) 'Нет единственного восстановленного процесса.'
        try { Wait-OwnedWindow $owned[0]; Stop-OwnedProcess $owned[0] } finally { $owned[0].Dispose() }
        Assert-ExactCacheInventory @($previous)
        Write-Host "Внешний helper B отклонил неверный ACK и восстановил A $previous из проверенного архива."
    }
    $settled = $true
} finally {
    # Не запускаем uninstall при неизвестном состоянии helper/installer.
    # Runner одноразовый; кэш, журнал и fixture на ошибке сохраняются.
    if ($settled) {
        $expected = if ($rejectHealth) { $previous } else { $version }
        Assert-InstalledVersion $expected
        $uninstaller = ([string](Get-Registration).UninstallString).Trim('"')
        Invoke-OwnedInstaller $uninstaller '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
        Assert-True (!(Test-Path -LiteralPath $key)) 'Uninstall нарушил контракт fixture.'
        Assert-PreservedData
    }
    if ($helper) { $helper.Dispose() }
}
