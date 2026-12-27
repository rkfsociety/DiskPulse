param([ValidateSet('LegacyUi','Success','RejectHealth','ModernUiSuccess','ModernUiRejectHealth')][string]$Scenario = 'Success')
$ErrorActionPreference = 'Stop'
# Реальный legacy UI из A либо внешний helper B из checkout, официальные A/B. Никаких пользовательских ПК,
# произвольных версий/путей или подменённых API/подтверждений успеха.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'rkfsociety/DiskPulse' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
    throw 'Интеграционная проверка разрешена только в выделенном Windows runner DiskPulse.'
}
$Product = 'DiskPulse'
$AppId = 'B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37'
$SetupName = 'DiskPulse-Setup.exe'
$Executable = 'DiskPulse.exe'
$MaxSetupBytes = 536870912L
$modernUi = $Scenario -cin @('ModernUiSuccess','ModernUiRejectHealth')
$rejectHealth = $Scenario -cin @('RejectHealth','ModernUiRejectHealth')
$previous = if ($modernUi) { '0.1.36' } else { '0.1.35' }
$version = if ($modernUi) { '0.1.37' } else { '0.1.36' }
# Пакеты закреплены по тегам/SHA. LegacyUi допускается только если latest всё ещё B.
$fixtures = @{
    '0.1.35' = @{ hash = 'c7d2b05773cfc24d67b9bcfb539212b2e6e1f529ec89bea24b4d0dca7a39c9f2'; size = 59184694L; sidecarHash = '29ea00965bdcea331bd001b4bac3f971269c9f3f39c009f893a7dbcd05100e6d' }
    '0.1.36' = @{ hash = 'b2e5e6ea382c9bf460906efee2b7c2ff6408c4dcc09feb8bdac1097318d2ea6b'; size = 59201357L; sidecarHash = '2dff857c99a1932f4fd3192d64d25edf0e616b1fc2e8fdb814f25111dc4b638e' }
    '0.1.37' = @{ hash = 'a43946cc5cd8fb5a0ea013c8c1f7906e427420e767bf2941c06fdddd3a74dd9a'; size = 59208082L; sidecarHash = '4f8f4439c58b0d9b7a5a9746c1993820208255947a4539933d53db8806a35c3d' }
}
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$dataProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiskPulse'
$cleanerProfile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Cleaner'
$cacheRoot = Join-Path $dataProfile 'Updates\rollback-v1'
$logs = Join-Path $dataProfile 'Logs'
$helperPath = Join-Path $PSScriptRoot 'installed-update.ps1'
$helperBlob = (& git -C (Split-Path -Parent $PSScriptRoot) rev-parse 'HEAD:scripts/installed-update.ps1')
if ($LASTEXITCODE -ne 0 -or $helperBlob -cne '9a70b63cb6dd3eab1436431dad825fa5fd69e7df') {
    throw 'Интеграция закреплена на точном опубликованном helper B.'
}
if (Test-Path -LiteralPath $key -ErrorAction Stop) { throw 'Runner уже имеет регистрацию DiskPulse.' }
if ([IO.Directory]::Exists($dataProfile) -or [IO.File]::Exists($dataProfile)) { throw 'Runner уже имеет профиль DiskPulse.' }
if ([IO.Directory]::Exists($cleanerProfile) -or [IO.File]::Exists($cleanerProfile)) { throw 'Runner уже имеет профиль Cleaner.' }
if (@(Get-Process -Name DiskPulse,DiskPulse.Helper -ErrorAction SilentlyContinue).Count -ne 0) { throw 'Runner уже имеет процесс DiskPulse.' }
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($helperPath, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
# Тот же код проверки/публикации пары, что и у helper, без запуска его main.
foreach ($name in @('Test-AbsoluteWindowsPath','Get-Registration','Get-Sha256','Test-StrictVersion','Assert-RegularPath',
    'Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson','New-SetupReceipt','Assert-SetupReceipt',
    'Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Write-CachePair','Save-VerifiedSetup',
    'Save-BoundedDownload','Read-ExactCachePair','Assert-NoPortableTransaction','Assert-InstalledFileVersion','Assert-InstalledVersion')) {
    $function = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
    Invoke-Expression $function[0].Extent.Text
}
function Assert-True([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}
$runnerRoot = Open-SafeDirectory $env:RUNNER_TEMP $false
$work = Join-Path $runnerRoot ('diskpulse-installed-helper-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { throw 'Каталог fixture уже существует.' }
Open-SafeDirectory $work $true | Out-Null
$target = Join-Path $work 'Custom install path'
$targetExe = Join-Path $target $Executable
$helper = $null
$settled = $false
function Get-PinnedSetup([string]$releaseVersion) {
    $pin = $fixtures[$releaseVersion]
    if ($null -eq $pin) { throw 'Неизвестная версия fixture.' }
    $folder = Join-Path $work $releaseVersion
    Open-SafeDirectory $folder $true | Out-Null
    $metadata = & gh release view "v$releaseVersion" --repo rkfsociety/DiskPulse --json tagName,isDraft,isPrerelease
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать официальный релиз fixture.' }
    $release = $metadata | ConvertFrom-Json
    Assert-True ($release.tagName -ceq "v$releaseVersion" -and $release.isDraft -eq $false -and $release.isPrerelease -eq $false) 'Неверный стабильный релиз.'
    & gh release download "v$releaseVersion" --repo rkfsociety/DiskPulse --pattern $SetupName --pattern "$SetupName.sha256" --dir $folder | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось скачать официальную пару fixture.' }
    $file = Join-Path $folder $SetupName
    $sidecar = Join-Path $folder "$SetupName.sha256"
    Assert-RegularPath $file $false
    Assert-RegularPath $sidecar $false
    Assert-True (([IO.FileInfo]::new($file)).Length -eq $pin.size -and
        ([IO.FileInfo]::new($sidecar)).Length -eq 64) 'Некорректный размер fixture.'
    $checksum = [IO.File]::ReadAllText($sidecar, [Text.UTF8Encoding]::new($false, $true))
    Assert-True ($checksum -cmatch '^[a-f0-9]{64}$' -and
        $checksum -ceq $pin.hash -and (Get-Sha256 $sidecar) -ieq $pin.sidecarHash -and
        (Get-Sha256 $file) -ieq $pin.hash) 'SHA fixture не совпадает с закреплённой суммой.'
    $actualVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    $expectedVersion = [version]($releaseVersion + '.0')
    Assert-True ($actualVersion.ProductVersion.Trim() -ceq $releaseVersion -and
        $actualVersion.FileMajorPart -eq $expectedVersion.Major -and $actualVersion.FileMinorPart -eq $expectedVersion.Minor -and
        $actualVersion.FileBuildPart -eq $expectedVersion.Build -and $actualVersion.FilePrivatePart -eq $expectedVersion.Revision) 'Версия установщика fixture не совпадает.'
    return $file
}
function Invoke-OwnedInstaller([string]$file, [string]$arguments) {
    Assert-RegularPath $file $false
    $process = Start-Process -FilePath $file -ArgumentList $arguments -PassThru
    try {
        # При timeout не запускаем другой installer: runner завершится изолированно.
        if (!$process.WaitForExit(180000)) { throw 'Установщик fixture не завершился.' }
        if ($process.ExitCode -ne 0) { throw "Установщик fixture завершился с кодом $($process.ExitCode)." }
    } finally { $process.Dispose() }
}
function Assert-OwnedProcess($process) {
    $process.Refresh()
    Assert-True (!$process.HasExited -and [string]::Equals($process.Path, $targetExe, [StringComparison]::OrdinalIgnoreCase)) 'Процесс не принадлежит точному каталогу fixture.'
}
function Wait-OwnedWindow($process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    while ([DateTime]::UtcNow -lt $deadline) {
        Assert-OwnedProcess $process
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            Add-Type -AssemblyName UIAutomationClient
            Add-Type -AssemblyName UIAutomationTypes
            $window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
            if ($window.Current.ProcessId -eq $process.Id -and !$window.Current.IsOffscreen) { return }
        }
        Start-Sleep -Milliseconds 200
    }
    throw 'У реального DiskPulse не открылось окно.'
}
function Stop-OwnedProcess($process) {
    if ($process.HasExited) { return }
    Assert-OwnedProcess $process
    $null = $process.CloseMainWindow()
    if (!$process.WaitForExit(15000)) {
        # Только исходный PID и проверенный executable из нашего временного каталога.
        Assert-OwnedProcess $process
        $process.Kill()
        if (!$process.WaitForExit(10000)) { throw 'Процесс fixture не завершился.' }
    }
}
function Assert-PinnedPair([string]$releaseVersion) {
    $directory = Join-Path $cacheRoot $releaseVersion
    $receipt = Read-ExactCachePair $directory $releaseVersion
    Assert-True ($receipt.sha256 -ceq $fixtures[$releaseVersion].hash -and $receipt.byteSize -eq $fixtures[$releaseVersion].size) 'Кэш fixture не соответствует закреплённым байтам.'
}
function Assert-ExactCacheInventory([string[]]$expected) {
    Open-SafeDirectory $cacheRoot $false | Out-Null
    $entries = @([IO.Directory]::EnumerateFileSystemEntries($cacheRoot))
    Assert-True ($entries.Count -eq $expected.Count) 'Неверное количество записей кэша.'
    foreach ($entry in $entries) {
        $name = [IO.Path]::GetFileName($entry)
        Assert-True ($expected -ccontains $name) 'В кэше осталась неизвестная запись.'
        Assert-PinnedPair $name
    }
    foreach ($releaseVersion in $expected) {
        Assert-PinnedPair $releaseVersion
    }
}
function Assert-PreservedData {
    Assert-True ([IO.File]::ReadAllText($sentinel) -ceq 'preserve') 'Утерян sentinel установки.'
    Assert-True ([IO.File]::ReadAllText($profileSentinel) -ceq 'preserve-profile') 'Утерян sentinel профиля Cleaner.'
    Assert-True ((Get-Sha256 $settingsPath) -ieq $settingsHash) 'Изменены сохранённые настройки дисков.'
}
function Assert-LatestIsPinnedB {
    $metadata = & gh release view --repo rkfsociety/DiskPulse --json tagName,isDraft,isPrerelease
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать latest для legacy UI.' }
    $release = $metadata | ConvertFrom-Json
    Assert-True ($release.tagName -ceq "v$version" -and $release.isDraft -eq $false -and
        $release.isPrerelease -eq $false) 'Legacy UI не допускается: latest больше не закреплённый B.'
    # До согласия сверяем обе текущие метазаписи с неизменяемыми пинами.
    foreach ($releaseVersion in @($previous,$version)) {
        $pin = $fixtures[$releaseVersion]
        $metadata = & gh api "repos/rkfsociety/DiskPulse/releases/tags/v$releaseVersion"
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать точный тег fixture.' }
        $release = $metadata | ConvertFrom-Json
        $setup = @($release.assets | Where-Object name -CEQ $SetupName)
        $sum = @($release.assets | Where-Object name -CEQ "$SetupName.sha256")
        Assert-True ($release.tag_name -ceq "v$releaseVersion" -and $release.draft -eq $false -and
            $release.prerelease -eq $false -and $setup.Count -eq 1 -and $sum.Count -eq 1 -and
            $setup[0].size -eq $pin.size -and $setup[0].digest -ceq ("sha256:" + $pin.hash) -and
            $sum[0].size -eq 64 -and $sum[0].digest -ceq ("sha256:" + $pin.sidecarHash)) 'Метаданные fixture изменились.'
    }
}
function Invoke-OwnedUiaButton($process, [string]$name, [string]$automationId = '') {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    while ([DateTime]::UtcNow -lt $deadline) {
        Assert-OwnedProcess $process
        $window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        Assert-True ($window.Current.ProcessId -eq $process.Id) 'UIA окно другого процесса.'
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
        $buttons = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) | Where-Object {
            $_.Current.ProcessId -eq $process.Id -and
            ($_.Current.Name -ceq $name -or ($automationId -and $_.Current.AutomationId -ceq $automationId)) -and
            $_.Current.IsEnabled
        })
        if ($buttons.Count -gt 1) { throw "Неоднозначная кнопка fixture: $name" }
        if ($buttons.Count -eq 1) {
            if ($buttons[0].Current.IsOffscreen) {
                $scrollItem = $null
                if ($buttons[0].TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern, [ref]$scrollItem)) {
                    $scrollItem.ScrollIntoView()
                }
                Start-Sleep -Milliseconds 250
                continue
            }
            $pattern = $null
            Assert-True ($buttons[0].TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) 'Кнопка не поддерживает UIA Invoke.'
            $pattern.Invoke()
            return
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Не найдена точная видимая кнопка fixture: $name"
}
function Write-OwnedLegacyDialogDiagnostics($process) {
    # Только окно принадлежащего fixture процесса. Никаких скриншотов,
    # произвольного текста/путей, значений полей или полного журнала в CI.
    try {
        Assert-OwnedProcess $process
        $window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        Assert-True ($window.Current.ProcessId -eq $process.Id) 'UIA окно другого процесса.'
        $walker = [Windows.Automation.TreeWalker]::ControlViewWalker
        $queue = [Collections.Generic.Queue[Windows.Automation.AutomationElement]]::new()
        $queue.Enqueue($window)
        $knownIds = @('SettingsNavButton','CheckUpdatesButton','UpdateStatusText','TitleText','MessageText','ConfirmButton','CancelButton')
        $knownNames = @('Настройки','Проверить обновления','Обновляю…','Обновление DiskPulse','Ошибка обновления','Установить','Позже','Закрыть','Понятно')
        $visited = 0
        $reported = 0
        while ($queue.Count -gt 0 -and $visited -lt 128) {
            $element = $queue.Dequeue()
            $visited++
            $state = $element.Current
            if ($state.ProcessId -ne $process.Id) { continue }
            $name = [string]$state.Name
            $id = [string]$state.AutomationId
            $kind = [string]$state.ControlType.ProgrammaticName
            if ($kind -notmatch '^ControlType\.[A-Za-z]+$') { $kind = 'other' }
            $match = [regex]::Match($name, '^Доступна версия (v?[0-9]{1,10}\.[0-9]{1,10}\.[0-9]{1,10})\.')
            $tag = if ($match.Success) { $match.Groups[1].Value } else { '-' }
            $idSafe = if ($knownIds -ccontains $id) { $id } else { '-' }
            $nameSafe = if ($knownNames -ccontains $name) { $name } else { '-' }
            $confirmText = $name.EndsWith('Скачать, проверить SHA-256 и обновить текущую копию?', [StringComparison]::Ordinal)
            $status = if ($name.StartsWith('Проверяем последний релиз на GitHub', [StringComparison]::Ordinal)) { 'checking' }
                elseif ($name.StartsWith('Установлена последняя версия', [StringComparison]::Ordinal)) { 'up-to-date' }
                elseif ($name.StartsWith('Опубликованных релизов пока нет', [StringComparison]::Ordinal)) { 'no-release' }
                elseif ($name -match 'Превышен лимит запросов к GitHub API|HTTP 429|HTTP 403') { 'rate-or-access' }
                elseif ($name -match 'Превышено время ожидания ответа от GitHub|Не удалось подключиться к GitHub') { 'network' }
                elseif ($name -match 'Некорректный номер версии|должен быть один файл|ведёт не на релиз DiskPulse') { 'metadata' }
                else { '-' }
            if ($idSafe -ne '-' -or $nameSafe -ne '-' -or $tag -ne '-' -or $confirmText -or $status -ne '-') {
                Write-Host ("Legacy UIA owned {0}: id={1}, label={2}, visible={3}, enabled={4}, nameChars={5}, tag={6}, confirmText={7}, status={8}" -f
                    $kind,$idSafe,$nameSafe,(!$state.IsOffscreen),$state.IsEnabled,$name.Length,$tag,$confirmText,$status)
                $reported++
            }
            $child = $walker.GetFirstChild($element)
            while ($child -and ($queue.Count + $visited) -lt 128) {
                $queue.Enqueue($child)
                $child = $walker.GetNextSibling($child)
            }
        }
        Write-Host ("Legacy UIA owned bounded nodes={0}, useful={1}, truncated={2}" -f $visited,$reported,($queue.Count -gt 0 -or $visited -ge 128))
    } catch { Write-Host ("Legacy UIA diagnostics unavailable: {0}" -f $_.Exception.GetType().Name) }
    try {
        $path = Join-Path $cleanerProfile 'app.log'
        if (![IO.File]::Exists($path)) { Write-Host 'Legacy app.log absent.'; return }
        Open-SafeDirectory $cleanerProfile $false | Out-Null
        Assert-RegularPath $path $false
        $stream = [IO.File]::Open($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
        try {
            $length = $stream.Length
            $size = [int][Math]::Min(65536L,$length)
            $null = $stream.Seek(-$size,[IO.SeekOrigin]::End)
            $bytes = [byte[]]::new($size)
            $read = 0
            while ($read -lt $size) {
                $count = $stream.Read($bytes,$read,$size-$read)
                if ($count -eq 0) { break }
                $read += $count
            }
        } finally { $stream.Dispose() }
        $log = [Text.Encoding]::UTF8.GetString($bytes,0,$read)
        # Только классификация исходного известного лог-сообщения; не печатаем
        # stack trace, пути, URL или содержимое данных приложения.
        $updateErrors = [regex]::Matches($log,'Ошибка проверки/установки обновлений').Count
        $rate = $log -match 'Превышен лимит запросов к GitHub API|Доступ к GitHub API временно ограничен'
        $network = $log -match 'Превышено время ожидания ответа от GitHub|Не удалось подключиться к GitHub'
        $metadata = $log -match 'содержит некорректный номер версии|должен быть один файл|ведёт не на релиз DiskPulse'
        $http = @([regex]::Matches($log,'(?:HTTP |Сервер GitHub вернул ошибку )([1-5][0-9]{2})') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique -First 8)
        Write-Host ("Legacy app.log sampledBytes={0}, updateErrorCount={1}, rateOrAccess={2}, network={3}, metadata={4}, HTTP={5}" -f
            $read,$updateErrors,$rate,$network,$metadata,($http -join ','))
    } catch { Write-Host ("Legacy app.log diagnostics unavailable: {0}" -f $_.Exception.GetType().Name) }
}
function Assert-OwnedUpdateDialog($process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    $prefix = "Доступна версия v$version."
    $suffix = 'Скачать, проверить SHA-256 и обновить текущую копию?'
    while ([DateTime]::UtcNow -lt $deadline) {
        Assert-OwnedProcess $process
        $window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
        Assert-True ($window.Current.ProcessId -eq $process.Id) 'UIA окно другого процесса.'
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
        $messages = @($window.FindAll([Windows.Automation.TreeScope]::Descendants, $condition) | Where-Object {
            $_.Current.ProcessId -eq $process.Id -and !$_.Current.IsOffscreen -and
            $_.Current.Name.StartsWith($prefix, [StringComparison]::Ordinal) -and
            $_.Current.Name.EndsWith($suffix, [StringComparison]::Ordinal)
        })
        if ($messages.Count -gt 1) { throw 'Неоднозначный диалог обновления.' }
        if ($messages.Count -eq 1) { return }
        Start-Sleep -Milliseconds 250
    }
    Write-OwnedLegacyDialogDiagnostics $process
    throw 'Legacy A не показал подтверждение именно закреплённой версии B; Install не нажата.'
}
function Assert-ModernUiResult([string]$log, [string]$nonce, [bool]$injected) {
    Assert-True ($nonce -cmatch '^[a-f0-9]{32}$') 'Не наблюдался nonce реального helper .36.'
    $cacheHit = $log.IndexOf('Предыдущий установщик проверен из локального кэша.', [StringComparison]::Ordinal)
    $installed = $log.IndexOf("Регистрация и файл подтверждены: $version.", [StringComparison]::Ordinal)
    Assert-True ($cacheHit -ge 0 -and $installed -gt $cacheHit -and
        !$log.Contains('Предыдущий установщик получен из официального релиза и проверен.')) 'Не доказаны cache hit и установка B.'
    Assert-PreservedData
    Assert-True (@([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*')).Count -eq 0) 'Транзакция осталась неопределённой.'
    Assert-PinnedPair $previous
    Assert-True ((Get-Sha256 (Join-Path (Join-Path $cacheRoot $previous) 'receipt.json')) -ceq
        $seedReceiptHashes[$previous]) 'Пара A изменилась.'
    if (!$rejectHealth) {
        $pattern = 'Обновление ' + [regex]::Escape($previous) + ' -> ' + [regex]::Escape($version) +
            ' завершено, подтверждён новый процесс PID ([1-9][0-9]*)\.'
        $matchesFound = [regex]::Matches($log, $pattern)
        $retired = $log.IndexOf("Устаревшая подтверждённая локальная пара 0.1.35 удалена; сохранены $version и $previous.", [StringComparison]::Ordinal)
        Assert-True ($matchesFound.Count -eq 1 -and $matchesFound[0].Index -gt $installed -and
            $retired -gt $matchesFound[0].Index) 'Не доказаны commit и строго последующее обслуживание.'
        Assert-InstalledVersion $version
        Assert-ExactCacheInventory @($previous,$version)
        Assert-True (![IO.File]::Exists((Join-Path $logs 'failed-update-version.txt'))) 'Маркер ошибки после успеха.'
        $childId = [int]$matchesFound[0].Groups[1].Value
        $child = Get-Process -Id $childId -ErrorAction Stop
        try {
            $null = $child.Handle
            Wait-OwnedWindow $child
            $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId=$childId"
            Assert-True ([string]::Equals($processInfo.ExecutablePath, $targetExe, [StringComparison]::OrdinalIgnoreCase) -and
                $processInfo.CommandLine -match ('--installed-update-ack\s+"?' + [regex]::Escape($nonce) + '"?(?:\s|$)')) 'PID/nonce реального B не совпали.'
            Stop-OwnedProcess $child
        } finally { $child.Dispose() }
        Write-Host "Встроенный helper .36: реальный .37 подтверждён своим окном/PID/nonce; .35 удалена только после commit."
    } else {
        $rejected = $log.IndexOf('Подтверждение запуска не относится к новому процессу.', [StringComparison]::Ordinal)
        $rolledBack = $log.IndexOf("Старая версия $previous восстановлена; процесс оставался жив 10 секунд (UI ACK недоступен).", [StringComparison]::Ordinal)
        # В точном helper отказ происходит только в Wait-InstalledHealth после Start-Process B и проверки HasExited.
        Assert-True ($injected -and $rejected -gt $installed -and $rolledBack -gt $rejected -and
            !$log.Contains('завершено, подтверждён новый процесс PID ') -and
            !$log.Contains('Устаревшая подтверждённая локальная пара ')) 'Не доказаны реальный запуск B, отказ ACK и последующий rollback.'
        Assert-InstalledVersion $previous
        Assert-ExactCacheInventory @('0.1.35',$previous)
        Assert-True ((Get-Sha256 (Join-Path (Join-Path $cacheRoot '0.1.35') 'receipt.json')) -ceq
            $seedReceiptHashes['0.1.35']) 'Старая пара .35 изменилась.'
        $failure = Join-Path $logs 'failed-update-version.txt'
        Assert-RegularPath $failure $false
        Assert-True ([IO.File]::ReadAllText($failure) -ceq $version) 'Нет marker неуспешной версии.'
        $owned = @(Get-Process -Name DiskPulse -ErrorAction SilentlyContinue | Where-Object {
            [string]::Equals($_.Path, $targetExe, [StringComparison]::OrdinalIgnoreCase)
        })
        Assert-True ($owned.Count -eq 1) 'Нет единственного восстановленного процесса.'
        try { Wait-OwnedWindow $owned[0]; Stop-OwnedProcess $owned[0] } finally { $owned[0].Dispose() }
        Write-Host "Встроенный helper .36 отказался от неправильного ACK после запуска .37; .36 восстановлена, обе прежние пары неизменны."
    }
}
function Invoke-OwnedUiUpgrade($app) {
    # Это реальный встроенный helper A. Успех определяется его собственным
    # логом и новым окном/версией; A не обязан создавать ACK или новый кэш B.
    Assert-LatestIsPinnedB
    Invoke-OwnedUiaButton $app 'Настройки' 'SettingsNavButton'
    Invoke-OwnedUiaButton $app 'Проверить обновления' 'CheckUpdatesButton'
    Assert-OwnedUpdateDialog $app
    Assert-LatestIsPinnedB
    # Не нажимаем вообще при другом тексте/версии диалога.
    Assert-OwnedUpdateDialog $app
    Invoke-OwnedUiaButton $app 'Установить'
    $deadline = [DateTime]::UtcNow.AddSeconds(330)
    $helperInfo = $null
    $payloadVerified = $false
    $helperProcess = $null
    $nonce = $null
    $injected = $false
    try {
        # Наблюдаем реальный дочерний helper A и staging B. Не завершаем
        # приложение вручную: A должен сам выйти после handoff.
        while ([DateTime]::UtcNow -lt $deadline) {
            if (!$helperInfo) {
                $candidates = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object {
                    $_.ParentProcessId -eq $app.Id -and
                    [string]::Equals($_.ExecutablePath, (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'), [StringComparison]::OrdinalIgnoreCase) -and
                    $_.CommandLine -match ('(?:^|\s)-ParentId\s+"?' + $app.Id + '"?(?:\s|$)') -and
                    $_.CommandLine -match ('(?:^|\s)-Version\s+"?' + [regex]::Escape($version) + '"?(?:\s|$)') -and
                    $_.CommandLine -match '(?:^|\s)-Product\s+"?DiskPulse"?(?:\s|$)' -and
                    $_.CommandLine -match '(?:^|\s)-SetupName\s+"?DiskPulse-Setup\.exe"?(?:\s|$)' -and
                    $_.CommandLine -match '(?:^|\s)-Executable\s+"?DiskPulse\.exe"?(?:\s|$)' -and
                    $_.CommandLine -match ('(?:^|\s)-AppId\s+"?' + [regex]::Escape($AppId) + '"?(?:\s|$)') -and
                    $_.CommandLine -match ('(?:^|\s)-TargetDirectory\s+"' + [regex]::Escape($target) + '\\{0,2}"(?:\s|$)')
                })
                if ($candidates.Count -gt 1) { throw 'Неоднозначный legacy helper fixture.' }
                if ($candidates.Count -eq 1) {
                    $helperInfo = $candidates[0]
                    $match = [regex]::Match($helperInfo.CommandLine, '(?:^|\s)-File\s+(?:"([^"]+)"|(\S+))')
                    Assert-True ($match.Success) 'Нет пути встроенного legacy helper.'
                    $scriptPath = if ($match.Groups[1].Success) { $match.Groups[1].Value } else { $match.Groups[2].Value }
                    $stagePath = [IO.Path]::GetDirectoryName($scriptPath)
                    Assert-True ([IO.Path]::GetFileName($scriptPath) -ceq 'installed-update.ps1' -and
                        [IO.Path]::GetFileName($stagePath) -cmatch '^DiskPulse-updater-[a-f0-9]{32}$' -and
                        [string]::Equals([IO.Path]::GetDirectoryName($stagePath), [IO.Path]::GetTempPath().TrimEnd('\'),
                            [StringComparison]::OrdinalIgnoreCase)) 'Legacy helper не из точного временного staging A.'
                    Open-SafeDirectory $stagePath $false | Out-Null
                    $payload = Join-Path $stagePath $SetupName
                    Assert-True ($helperInfo.CommandLine -match ('(?:^|\s)-SetupPath\s+(?:"' +
                        [regex]::Escape($payload) + '"|' + [regex]::Escape($payload) + ')(?:\s|$)')) 'Legacy helper получил другой SetupPath.'
                    Assert-RegularPath $payload $false
                    Assert-True (([IO.FileInfo]::new($payload)).Length -eq $fixtures[$version].size -and
                        (Get-Sha256 $payload) -ieq $fixtures[$version].hash) 'Встроенный A скачал не те байты B.'
                    if ($modernUi) {
                        # Точный извлечённый helper .36: допустимы только BOM и CRLF/LF.
                        Assert-RegularPath $scriptPath $false
                        Assert-True (([IO.FileInfo]::new($scriptPath)).Length -le 262144) 'Helper A слишком велик.'
                        $actualBytes = [IO.File]::ReadAllBytes($scriptPath)
                        Assert-True ($actualBytes.Length -ge 3 -and $actualBytes[0] -eq 239 -and
                            $actualBytes[1] -eq 187 -and $actualBytes[2] -eq 191) 'Helper A без BOM.'
                        $decoder = [Text.UTF8Encoding]::new($false,$true)
                        $expectedText = $decoder.GetString([IO.File]::ReadAllBytes($helperPath))
                        if ($expectedText.StartsWith([string][char]0xFEFF, [StringComparison]::Ordinal)) { $expectedText = $expectedText.Substring(1) }
                        $expectedText = $expectedText.Replace("`r`n","`n")
                        $actualText = $decoder.GetString($actualBytes).Substring(1).Replace("`r`n","`n")
                        Assert-True ($actualText -ceq $expectedText) 'Встроенный helper A не соответствует исходнику .36.'
                        Write-Host ("Подтверждён извлечённый helper .36 SHA-256: " + (Get-Sha256 $scriptPath))
                    }
                    $payloadVerified = $true
                    $helperProcess = Get-Process -Id $helperInfo.ProcessId -ErrorAction Stop
                    $null = $helperProcess.Handle
                }
            }
            if ($helperProcess -and $helperProcess.HasExited) { break }
            if ($modernUi -and $helperProcess) {
                $stages = @([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*'))
                Assert-True ($stages.Count -le 1) 'Неоднозначная транзакция fixture.'
                if ($stages.Count -eq 1) {
                    $stage = $stages[0]
                    $name = [IO.Path]::GetFileName($stage)
                    Assert-True ($name -cmatch '^\.stage-[a-f0-9]{32}$') 'Некорректный каталог stage.'
                    $observed = $name.Substring(7)
                    Assert-True (!$nonce -or $nonce -ceq $observed) 'Транзакция fixture изменилась.'
                    $nonce = $observed
                    if ($rejectHealth -and !$injected -and [IO.File]::Exists((Join-Path $stage 'transaction.json'))) {
                        Open-SafeDirectory $stage $false | Out-Null
                        # Только намеренно неправильный ACK, CreateNew не заменит настоящее подтверждение.
                        $stream = [IO.File]::Open((Join-Path $stage 'healthy.json'), [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                        try {
                            $bytes = [Text.UTF8Encoding]::new($false).GetBytes('{"schema":1,"fixtureReject":true}')
                            $stream.Write($bytes, 0, $bytes.Length)
                            $stream.Flush($true)
                        } finally { $stream.Dispose() }
                        $injected = $true
                    }
                }
            }
            Start-Sleep -Milliseconds $(if ($modernUi) { 50 } else { 300 })
        }
        Assert-True ($payloadVerified -and $helperProcess -and $helperProcess.HasExited -and
            $helperProcess.ExitCode -eq $(if ($modernUi -and $rejectHealth) { 1 } else { 0 })) 'Не доказано ожидаемое завершение встроенного helper.'
        Assert-True ($app.HasExited -and $app.ExitCode -eq 0) 'A не завершился естественно после UI handoff.'
        $logPath = Join-Path $logs 'installed-update.log'
        Assert-RegularPath $logPath $false
        Assert-True (([IO.FileInfo]::new($logPath)).Length -le 131072) 'Некорректный объём журнала legacy fixture.'
        $log = [IO.File]::ReadAllText($logPath)
        Write-Host $log
        if ($modernUi) {
            Assert-ModernUiResult $log $nonce $injected
            return
        }
        Assert-True ($log.Contains('Предыдущий установщик проверен.') -and
            $log.Contains("Регистрация и файл подтверждены: $version.")) 'Нет фактического legacy подтверждения установки B.'
        $pattern = 'Обновление ' + [regex]::Escape($previous) + ' -> ' + [regex]::Escape($version) +
            ' завершено, новый процесс PID ([1-9][0-9]*)\.'
        $found = [regex]::Matches($log, $pattern)
        Assert-True ($found.Count -eq 1) 'Нет единственного PID legacy запуска B.'
        Assert-InstalledVersion $version
        $newApp = Get-Process -Id ([int]$found[0].Groups[1].Value) -ErrorAction Stop
        try {
            Wait-OwnedWindow $newApp
            Assert-PreservedData
            Assert-True (![IO.Directory]::Exists($cacheRoot)) 'Legacy helper неожиданно создал новый rollback-кэш.'
            Assert-True (![IO.File]::Exists((Join-Path $logs 'failed-update-version.txt'))) 'Legacy helper оставил marker ошибки.'
            Stop-OwnedProcess $newApp
        } finally { $newApp.Dispose() }
        Write-Host "Реальный legacy UI A $previous -> B ${version}: A сам завершился, staging SHA, Inno, PID/окно B и данные подтверждены. Новый ACK и кэш не ожидаются."
    } finally {
        if ($helperProcess) { $helperProcess.Dispose() }
    }
}
try {
    $old = Get-PinnedSetup $previous
    $new = Get-PinnedSetup $version
    if ($modernUi) { $older = Get-PinnedSetup '0.1.35' }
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
    if ($modernUi) {
        # Обе пары получены и проверены до начала UI. Старую .35 не удаляем сами.
        Open-SafeDirectory $cacheRoot $true | Out-Null
        foreach ($seed in @(@{ version='0.1.35'; setup=$older }, @{ version=$previous; setup=$old })) {
            $verified = Join-Path $work ("verified-" + $seed.version + ".exe")
            $receipt = Save-VerifiedSetup $seed.version $verified $seed.setup
            Assert-True ($receipt.sha256 -ceq $fixtures[$seed.version].hash) 'Неверный официальный SHA seed.'
            Write-CachePair (Join-Path $cacheRoot $seed.version) $verified $receipt
        }
        Assert-ExactCacheInventory @('0.1.35',$previous)
        $seedReceiptHashes = @{}
        foreach ($seedVersion in @('0.1.35',$previous)) {
            $seedReceiptHashes[$seedVersion] = Get-Sha256 (Join-Path (Join-Path $cacheRoot $seedVersion) 'receipt.json')
        }
    }
    if ($Scenario -ceq 'LegacyUi' -or $modernUi) {
        $app = Start-Process -FilePath $targetExe -PassThru
        try {
            Wait-OwnedWindow $app
            Invoke-OwnedUiUpgrade $app
        } finally { $app.Dispose() }
        $settled = $true
        return
    }
    # A получен и проверен до начала обновления. Во время helper используется
    # локальная пара, а не скачивание старого релиза.
    Open-SafeDirectory $cacheRoot $true | Out-Null
    $verifiedOld = Join-Path $work 'verified-previous.exe'
    $oldReceipt = Save-VerifiedSetup $previous $verifiedOld $old
    Assert-True ($oldReceipt.sha256 -ceq $fixtures[$previous].hash) 'Официальный API A не соответствует закреплённому SHA.'
    Write-CachePair (Join-Path $cacheRoot $previous) $verifiedOld $oldReceipt
    Assert-ExactCacheInventory @($previous)
    $app = Start-Process -FilePath $targetExe -PassThru
    try {
        Wait-OwnedWindow $app
        $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $helperPath + '"' +
            ' -Product DiskPulse -AppId ' + $AppId + ' -SetupName ' + $SetupName + ' -Executable ' + $Executable +
            ' -Version ' + $version + ' -ParentId ' + $app.Id + ' -TargetDirectory "' + $target + '" -SetupPath "' + $new + '"'
        $helper = Start-Process -FilePath $powershell -ArgumentList $arguments -PassThru
        Stop-OwnedProcess $app
    } finally { $app.Dispose() }
    $nonce = $null
    $injected = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(300)
    while (!$helper.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        # Только один stage из свежего cacheRoot. Не удерживать transaction.json:
        # открытый дескриптор мог бы помешать атомарной замене фаз helper.
        $stages = @([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*'))
        if ($stages.Count -gt 1) { throw 'В fixture более одной транзакции.' }
        if ($stages.Count -eq 1) {
            $stage = $stages[0]
            $name = [IO.Path]::GetFileName($stage)
            if ($name -cmatch '^\.stage-([a-f0-9]{32})$') {
                $observed = $Matches[1]
                if ($nonce -and $nonce -cne $observed) { throw 'Транзакция fixture изменилась.' }
                $nonce = $observed
                if ($Scenario -ceq 'RejectHealth' -and !$injected -and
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
    Assert-True ($log.Contains('Предыдущий установщик проверен из локального кэша.') -and
        !$log.Contains('Предыдущий установщик получен из официального релиза и проверен.')) 'Helper использовал legacy fallback вместо кэша.'
    Assert-PinnedPair $previous
    Assert-True ($log.Contains("Регистрация и файл подтверждены: $version.")) 'Не подтверждена реальная установка B.'
    Assert-PreservedData
    Assert-True (@([IO.Directory]::EnumerateDirectories($cacheRoot, '.stage-*')).Count -eq 0) 'Транзакция не завершена штатно.'
    if ($Scenario -ceq 'Success') {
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
        Write-Host "Реальный helper A $previous -> B $version подтвердил окно, PID, nonce, регистрацию и cache hit."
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
        Write-Host "Реальный helper отклонил неверный ACK и восстановил A $previous из проверенного кэша."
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
