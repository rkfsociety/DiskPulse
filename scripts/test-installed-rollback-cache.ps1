$ErrorActionPreference = 'Stop'
# Никакого реестра, сетевого скачивания или установки: только синтетические байты на Windows CI.
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Проверка разрешена только в изолированном Windows runner GitHub Actions.'
}
$Product = 'DiskPulse'
$AppId = 'B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37'
$SetupName = 'DiskPulse-Setup.exe'
$Executable = 'DiskPulse.exe'
$MaxSetupBytes = 536870912L
$path = Join-Path $PSScriptRoot 'installed-update.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($name in @('Write-UpdateLog','Write-FailureMarker','Clear-FailureMarker','Get-Sha256','Test-StrictVersion','Assert-RegularPath','Open-SafeDirectory','Read-BoundedJson','Write-AtomicJson',
    'New-SetupReceipt','Assert-SetupReceipt','Assert-SetupBytes','Copy-SetupBytes','Read-CachePair','Copy-CachedSetup',
    'Write-CachePair','Assert-CacheDestination','Publish-CachePair','Save-VerifiedArchiveSetup','Save-VerifiedSetup','Read-ExactCachePair','Get-VerifiedCacheInventory',
    'Assert-NoPortableTransaction','Assert-InstalledFileVersion','Assert-InstalledVersion','Assert-CacheReady','Assert-SameCacheReceipt','Assert-RetainedCachePairs','Retire-ConfirmedCachePairs','Set-TransactionPhase',
    'Test-HealthReceipt','Publish-NewCacheAfterHealth','Remove-OwnPair','Remove-ResolvedStage','Assert-CommittedStageJournal','Complete-CommittedStage')) {
    $function = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
    Invoke-Expression $function[0].Extent.Text
}
function Assert-True([bool]$condition, [string]$message) {
    if (!$condition) { throw $message }
}
function Assert-Rejected([scriptblock]$action, [string]$message) {
    $rejected = $false
    try { & $action | Out-Null } catch { $rejected = $true }
    Assert-True $rejected $message
}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('diskpulse-cache-test-' + [Guid]::NewGuid().ToString('N'))
$junction = $null
try {
    Open-SafeDirectory $fixture $true | Out-Null
    $cache = Join-Path $fixture 'cache'
    Open-SafeDirectory $cache $true | Out-Null
    # Реальная версия PE-файла установленной пары без реестра пользователя.
    # Не запускаем ни приложение DiskPulse, ни helper.
    $target = Join-Path $fixture 'installed'
    Open-SafeDirectory $target $true | Out-Null
    $versionProbe = Join-Path $env:SystemRoot 'System32\cmd.exe'
    $probeVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($versionProbe)
    $script:fixturePairVersion = "$($probeVersion.FileMajorPart).$($probeVersion.FileMinorPart).$($probeVersion.FileBuildPart)"
    function Get-Registration { return [pscustomobject]@{ DisplayVersion = $script:fixturePairVersion } }
    $appProbe = Join-Path $target $Executable
    $helperProbe = Join-Path $target 'DiskPulse.Helper.exe'
    [IO.File]::Copy($versionProbe, $appProbe)
    [IO.File]::Copy($versionProbe, $helperProbe)
    Assert-InstalledVersion $script:fixturePairVersion
    [IO.File]::WriteAllBytes($helperProbe, [byte[]](1..64))
    Assert-Rejected { Assert-InstalledVersion $script:fixturePairVersion } 'Несовпадающий helper принят.'
    [IO.File]::Delete($helperProbe)
    Assert-Rejected { Assert-InstalledVersion $script:fixturePairVersion } 'Отсутствующий helper принят.'
    [IO.File]::Copy($versionProbe, $helperProbe)
    Assert-InstalledVersion $script:fixturePairVersion
    $portableMarker = Join-Path $target '.diskpulse-update'
    Open-SafeDirectory $portableMarker $true | Out-Null
    [IO.File]::WriteAllText((Join-Path $portableMarker 'sentinel'), 'preserve')
    Assert-Rejected { Assert-InstalledVersion $script:fixturePairVersion } 'Inno проигнорировал portable-транзакцию.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $portableMarker 'sentinel')) -eq 'preserve') 'Изменена portable-транзакция.'
    [IO.File]::Delete((Join-Path $portableMarker 'sentinel'))
    [IO.Directory]::Delete($portableMarker, $false)
    [IO.File]::WriteAllText($portableMarker, 'keep')
    Assert-Rejected { Assert-InstalledVersion $script:fixturePairVersion } 'Принят portable-marker другого типа.'
    Assert-True ([IO.File]::ReadAllText($portableMarker) -eq 'keep') 'Изменён portable-marker.'
    [IO.File]::Delete($portableMarker)
    Assert-InstalledVersion $script:fixturePairVersion

    $old = Join-Path $fixture 'old.bin'
    $new = Join-Path $fixture 'new.bin'
    [IO.File]::WriteAllBytes($old, [byte[]](1..64))
    [IO.File]::WriteAllBytes($new, [byte[]](65..128))
    $oldReceipt = New-SetupReceipt '0.1.35' 64 (Get-Sha256 $old) 'github-api'
    $newReceipt = New-SetupReceipt '0.1.36' 64 (Get-Sha256 $new) 'sha256-sidecar'
    $copy = Join-Path $fixture 'copied.exe'
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) 'Отсутствующий кэш ошибочно принят.'
    # Точный legacy fallback без сети: API подменён синтетической метаинформацией,
    # переданный файл всё равно проверяется по размеру и официальному SHA.
    $script:fixtureDigestMode = 'api'
    $script:fixtureSidecar = (Get-Sha256 $old).ToLowerInvariant()
    function Invoke-RestMethod {
        param([string]$Uri, $Headers, [int]$TimeoutSec)
        if ($Uri -cne 'https://api.github.com/repos/rkfsociety/DiskPulse/releases/tags/v0.1.35') {
            throw 'Неожиданный адрес синтетического API.'
        }
        $digest = if ($script:fixtureDigestMode -ceq 'api') { 'sha256:' + (Get-Sha256 $old) }
            elseif ($script:fixtureDigestMode -ceq 'invalid') { 'malformed' } else { $null }
        return [pscustomobject]@{
            tag_name = 'v0.1.35'; draft = $false; prerelease = $false
            assets = @([pscustomobject]@{ name = $SetupName; size = 64
                browser_download_url = "https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.35/$SetupName"
                digest = $digest
            }, [pscustomobject]@{ name = "$SetupName.sha256"; size = 64
                browser_download_url = "https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.35/$SetupName.sha256"
            })
        }
    }
    function Save-BoundedDownload {
        param([string]$url, [string]$destination, [long]$expectedSize)
        if ($url -cne "https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.35/$SetupName.sha256" -or $expectedSize -ne 64) {
            throw 'Неожиданный адрес/размер sidecar fixture.'
        }
        [IO.File]::WriteAllText($destination, $script:fixtureSidecar, [Text.UTF8Encoding]::new($false))
    }
    $legacy = Join-Path $fixture 'legacy.exe'
    $legacyReceipt = Save-VerifiedSetup '0.1.35' $legacy $old
    Assert-True ($legacyReceipt.sha256 -ceq $oldReceipt.sha256 -and (Get-Sha256 $legacy) -eq (Get-Sha256 $old)) 'Legacy fallback не проверил пакет.'
    Assert-Rejected { Save-VerifiedSetup '0.1.34' (Join-Path $fixture 'unavailable.exe') $old } 'Неверный старый тег принят.'
    # Для DiskPulse опубликован именно bare 64-hex setup sidecar, а не
    # общий список сумм. Проверяем fallback при отсутствии API digest.
    $script:fixtureDigestMode = 'sidecar'
    $sidecarPath = Join-Path $fixture 'legacy-sidecar.exe'
    $sidecarReceipt = Save-VerifiedSetup '0.1.35' $sidecarPath $old
    Assert-True ($sidecarReceipt.digestSource -ceq 'sha256-sidecar' -and
        $sidecarReceipt.sha256 -ceq $oldReceipt.sha256 -and (Get-Sha256 $sidecarPath) -eq (Get-Sha256 $old)) 'Bare sidecar DiskPulse не принят.'
    $script:fixtureSidecar = 'z' * 64
    Assert-Rejected { Save-VerifiedSetup '0.1.35' (Join-Path $fixture 'bad-sidecar.exe') $old } 'Принят не-hex sidecar.'
    $script:fixtureSidecar = 'a' * 64
    Assert-Rejected { Save-VerifiedSetup '0.1.35' (Join-Path $fixture 'wrong-sidecar.exe') $old } 'Принята неверная сумма sidecar.'
    $script:fixtureSidecar = (Get-Sha256 $old).ToLowerInvariant()
    $script:fixtureDigestMode = 'invalid'
    Assert-Rejected { Save-VerifiedSetup '0.1.35' (Join-Path $fixture 'bad-digest.exe') $old } 'Неверный API digest не должен скрываться корректным sidecar.'
    $script:fixtureDigestMode = 'api'
    # Точная копия предыдущего установщика в целевом релизе. Старый endpoint
    # недоступен: fixture разрешает только запрос целевого релиза.
    $originalReleaseReader = (Get-Item Function:\Invoke-RestMethod).ScriptBlock
    $originalDownload = (Get-Item Function:\Save-BoundedDownload).ScriptBlock
    $originalPeVersion = (Get-Item Function:\Assert-InstalledFileVersion).ScriptBlock
    $script:fixtureArchiveMode = 'valid'
    $script:fixtureArchiveReads = 0
    function Invoke-RestMethod {
        param([string]$Uri, $Headers, [int]$TimeoutSec)
        if ($Uri -cne 'https://api.github.com/repos/rkfsociety/DiskPulse/releases/tags/v0.1.41') { throw 'Старый endpoint недоступен.' }
        $script:fixtureArchiveReads++
        $name = 'DiskPulse-rollback-0.1.35-Setup.exe'
        $hash = (Get-Sha256 $old).ToLowerInvariant()
        $asset = [pscustomobject]@{
            name=$name; size=64; digest="sha256:$hash"
            browser_download_url="https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.41/$name"
        }
        switch ($script:fixtureArchiveMode) {
            'wrong-url' { $asset.browser_download_url = "https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.40/$name" }
            'wrong-hash' { $asset.digest = 'sha256:' + ('a' * 64) }
            'no-digest' { $asset.digest = $null }
            'wrong-size' { $asset.size = 65 }
        }
        $assets = @($asset)
        if ($script:fixtureArchiveMode -ceq 'missing') { $assets = @() }
        if ($script:fixtureArchiveMode -ceq 'duplicate') { $assets = @($asset,$asset) }
        $tag = if ($script:fixtureArchiveMode -ceq 'wrong-tag') { 'v0.1.40' } else { 'v0.1.41' }
        return [pscustomobject]@{tag_name=$tag; draft=$false; prerelease=$false; assets=$assets}
    }
    function Save-BoundedDownload([string]$url, [string]$destination, [long]$expectedSize) {
        if ($url -cne 'https://github.com/rkfsociety/DiskPulse/releases/download/v0.1.41/DiskPulse-rollback-0.1.35-Setup.exe' -or $expectedSize -ne 64) {
            throw 'Неожиданный архив fixture.'
        }
        [IO.File]::Copy($old,$destination)
    }
    # Synthetic byte fixture не является PE; настоящий PE checker уже проверен
    # выше на системном файле и выполняется в post-publication integration.
    function Assert-InstalledFileVersion([string]$file, [string]$releaseVersion) {
        Assert-True ([IO.File]::Exists($file) -and $releaseVersion -ceq '0.1.35') 'Неверная версия PE-проверки fixture.'
    }
    $archivePath = Join-Path $fixture 'archived.exe'
    $archiveReceipt = Save-VerifiedArchiveSetup '0.1.35' '0.1.41' $archivePath
    Assert-True ($archiveReceipt.sha256 -ceq $oldReceipt.sha256 -and
        $archiveReceipt.sourceTag -ceq 'v0.1.35' -and (Get-Sha256 $archivePath) -eq (Get-Sha256 $old)) 'Архив не сохранил оригинальный пакет.'
    foreach ($case in @('wrong-url','wrong-hash','no-digest','wrong-size','duplicate','wrong-tag')) {
        $script:fixtureArchiveMode = $case
        Assert-Rejected { Save-VerifiedArchiveSetup '0.1.35' '0.1.41' (Join-Path $fixture "archive-$case.exe") } "Некорректный архив принят: $case."
    }
    $script:fixtureArchiveMode = 'missing'
    $absent = Join-Path $fixture 'archive-missing.exe'
    Assert-True ($null -eq (Save-VerifiedArchiveSetup '0.1.35' '0.1.41' $absent) -and ![IO.File]::Exists($absent)) 'Отсутствующий архив создал пакет.'
    $readsBefore = $script:fixtureArchiveReads
    Assert-Rejected { Save-VerifiedArchiveSetup '0.1.41' '0.1.41' (Join-Path $fixture 'same-version.exe') } 'Принят архив текущей версии.'
    Assert-True ($script:fixtureArchiveReads -eq $readsBefore) 'Вызван архив без допустимого старого пакета.'
    Set-Item Function:\Invoke-RestMethod $originalReleaseReader
    Set-Item Function:\Save-BoundedDownload $originalDownload
    Set-Item Function:\Assert-InstalledFileVersion $originalPeVersion
    $oldPair = Join-Path $cache '0.1.35'
    Write-CachePair $oldPair $old $oldReceipt
    $copiedReceipt = Copy-CachedSetup $cache '0.1.35' $copy
    Assert-True ($null -ne $copiedReceipt -and (Get-Sha256 $copy) -eq (Get-Sha256 $old)) 'Не удалось прочитать точную пару.'
    [IO.File]::Delete($copy)

    # Несовпадающие поля, битый receipt и содержимое не дают локального rollback.
    $receiptPath = Join-Path $oldPair 'receipt.json'
    $valid = [IO.File]::ReadAllText($receiptPath)
    foreach ($case in @(
        @{ name = 'product'; value = 'PCPulse' },
        @{ name = 'product'; value = @('DiskPulse') },
        @{ name = 'appId'; value = 'wrong' },
        @{ name = 'appId'; value = @($AppId) },
        @{ name = 'setupName'; value = '../arbitrary.exe' },
        @{ name = 'version'; value = '0.1.34' },
        @{ name = 'sourceTag'; value = 'v0.1.34' },
        @{ name = 'byteSize'; value = 65 },
        @{ name = 'byteSize'; value = '64' },
        @{ name = 'sha256'; value = ('a' * 64) }
    )) {
        $invalid = $valid | ConvertFrom-Json
        $invalid.PSObject.Properties[$case.name].Value = $case.value
        Write-AtomicJson $receiptPath $invalid
        Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) "Принято некорректное поле $($case.name)."
    }
    [IO.File]::WriteAllText($receiptPath, ('[' + $valid + ']'), [Text.UTF8Encoding]::new($false))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) 'Принят одноэлементный массив receipt.'
    [IO.File]::WriteAllText($receiptPath, 'broken')
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) 'Принят битый receipt.'
    [IO.File]::WriteAllBytes($receiptPath, [byte[]]::new(8193))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) 'Принят большой receipt.'
    [IO.File]::WriteAllText($receiptPath, $valid, [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllBytes((Join-Path $oldPair $SetupName), [byte[]](65..128))
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.35' $copy)) 'Принят изменённый пакет.'
    [IO.File]::WriteAllBytes((Join-Path $oldPair $SetupName), [byte[]](1..64))

    # Путь ссылки не читается; sentinel в цели остаётся.
    $outside = Join-Path $fixture 'outside'
    Open-SafeDirectory $outside $true | Out-Null
    [IO.File]::WriteAllText((Join-Path $outside 'sentinel.txt'), 'preserve')
    $junction = Join-Path $cache '0.1.34'
    New-Item -ItemType Junction -Path $junction -Target $outside | Out-Null
    Assert-True ($null -eq (Copy-CachedSetup $cache '0.1.34' $copy)) 'Принята junction.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $outside 'sentinel.txt')) -eq 'preserve') 'Изменена цель junction.'
    [IO.Directory]::Delete($junction, $false)
    $junction = $null

    # Подготовка и неверное подтверждение не публикуют новый пакет.
    $nonce = [Guid]::NewGuid().ToString('N')
    $stage = Join-Path $cache ".stage-$nonce"
    Open-SafeDirectory $stage $true | Out-Null
    Write-CachePair (Join-Path $stage 'new-pair') $new $newReceipt
    Set-TransactionPhase $stage $nonce '0.1.35' '0.1.36' 'prepared'
    Assert-Rejected { Assert-CacheReady $cache '0.1.35' } 'Неизвестная транзакция не блокирует новый запуск.'
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Публикация до health.'
    Assert-True (![IO.Directory]::Exists((Join-Path $cache '0.1.36'))) 'Новый receipt опубликован преждевременно.'
    Set-TransactionPhase $stage $nonce '0.1.35' '0.1.36' 'validating'
    $ack = [ordered]@{ schema = 1; product = $Product; appId = $AppId; version = '0.1.36'; nonce = $nonce; pid = 124 }
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принят PID другого процесса.'
    Assert-True (![IO.Directory]::Exists((Join-Path $cache '0.1.36'))) 'Пакет опубликован при неверном PID.'
    $ack.pid = '123'
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принят PID нечислового типа.'
    $ack.pid = 123
    $ack.product = @('DiskPulse')
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Assert-Rejected { Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123 } 'Принято поле продукта-массив.'
    $ack.product = 'DiskPulse'
    Write-AtomicJson (Join-Path $stage 'healthy.json') $ack
    Publish-NewCacheAfterHealth $cache $stage $newReceipt $nonce 123
    $published = Read-CachePair (Join-Path $cache '0.1.36') '0.1.36'
    Assert-True ($published.sha256 -ceq $newReceipt.sha256) 'Опубликована не та пара.'
    Assert-True ((Read-CachePair $oldPair '0.1.35').sha256 -ceq $oldReceipt.sha256) 'Потерян предыдущий пакет.'
    # При действительном committed единственный путь к retirement сначала
    # повторно проверяет журнал и PID. Только реестр здесь синтетический.
    $script:fixtureInstalledVersion = '0.1.36'
    function Assert-InstalledVersion([string]$releaseVersion) {
        Assert-True ($releaseVersion -ceq $script:fixtureInstalledVersion) 'Версия синтетической регистрации не совпадает.'
    }
    function Assert-CommittedFixturePreserved {
        Assert-True ([IO.Directory]::Exists($stage)) 'Потерян committed stage после отказа проверки.'
        Assert-SameCacheReceipt (Read-ExactCachePair $oldPair '0.1.35') $oldReceipt
        Assert-SameCacheReceipt (Read-ExactCachePair (Join-Path $cache '0.1.36') '0.1.36') $newReceipt
    }
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Фаза validating допущена к cleanup.'
    Assert-CommittedFixturePreserved
    Set-TransactionPhase $stage $nonce '0.1.35' '0.1.36' 'committed'
    $journalPath = Join-Path $stage 'transaction.json'
    $ackPath = Join-Path $stage 'healthy.json'
    $validJournal = [IO.File]::ReadAllText($journalPath)
    $validAck = [IO.File]::ReadAllText($ackPath)
    [IO.File]::Delete($journalPath)
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Отсутствующий journal допущен.'
    Assert-CommittedFixturePreserved
    [IO.File]::WriteAllText($journalPath, 'broken')
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Битый journal допущен.'
    Assert-CommittedFixturePreserved
    foreach ($case in @(
        @{ name = 'schema'; value = '1' },
        @{ name = 'product'; value = 'PCPulse' },
        @{ name = 'appId'; value = 'wrong' },
        @{ name = 'setupName'; value = 'else.exe' },
        @{ name = 'phase'; value = 'rolled_back' },
        @{ name = 'version'; value = '0.1.37' },
        @{ name = 'previousVersion'; value = '0.1.34' },
        @{ name = 'previousVersion'; value = @('0.1.35') },
        @{ name = 'nonce'; value = ('a' * 32) }
    )) {
        $invalid = $validJournal | ConvertFrom-Json
        $invalid.PSObject.Properties[$case.name].Value = $case.value
        Write-AtomicJson $journalPath $invalid
        Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } "Несовпадающий journal $($case.name) допущен."
        Assert-CommittedFixturePreserved
    }
    [IO.File]::WriteAllText($journalPath, $validJournal, [Text.UTF8Encoding]::new($false))
    [IO.File]::Delete($ackPath)
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Отсутствующий ACK допущен.'
    Assert-CommittedFixturePreserved
    [IO.File]::WriteAllText($ackPath, 'broken')
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Битый ACK допущен.'
    Assert-CommittedFixturePreserved
    foreach ($case in @(
        @{ name = 'pid'; value = 124 },
        @{ name = 'pid'; value = '123' },
        @{ name = 'nonce'; value = ('b' * 32) },
        @{ name = 'version'; value = '0.1.37' }
    )) {
        $invalid = $validAck | ConvertFrom-Json
        $invalid.PSObject.Properties[$case.name].Value = $case.value
        Write-AtomicJson $ackPath $invalid
        Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } "Несовпадающий ACK $($case.name) допущен."
        Assert-CommittedFixturePreserved
    }
    [IO.File]::WriteAllText($ackPath, $validAck, [Text.UTF8Encoding]::new($false))
    $script:fixtureInstalledVersion = '0.1.35'
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Несовпадающая регистрация допущена к cleanup.'
    Assert-CommittedFixturePreserved
    $script:fixtureInstalledVersion = '0.1.36'
    $stagePrior = Join-Path $stage 'previous-pair'
    Write-CachePair $stagePrior $old $oldReceipt
    $stagePriorSetup = Join-Path $stagePrior $SetupName
    [IO.File]::WriteAllBytes($stagePriorSetup, [byte[]](64..127))
    Assert-Rejected { Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123 } 'Повреждённая stage-пара допущена к cleanup.'
    Assert-CommittedFixturePreserved
    Assert-True ([IO.Directory]::Exists($stagePrior)) 'Потеряна stage-пара.'
    [IO.File]::Copy($old, $stagePriorSetup, $true)
    Complete-CommittedStage $cache $stage $newReceipt $oldReceipt $nonce 123
    Assert-True (![IO.Directory]::Exists($stage)) 'Проверенная committed stage не очищена.'
    Assert-SameCacheReceipt (Read-ExactCachePair $oldPair '0.1.35') $oldReceipt
    Assert-SameCacheReceipt (Read-ExactCachePair (Join-Path $cache '0.1.36') '0.1.36') $newReceipt

    # Конфликтующий официальный пакет не перезаписывается, атомарный Move не начат.
    $conflictReceipt = New-SetupReceipt '0.1.37' 64 (Get-Sha256 $old) 'github-api'
    $otherReceipt = New-SetupReceipt '0.1.37' 64 (Get-Sha256 $new) 'github-api'
    $conflict = Join-Path $cache '0.1.37'
    Write-CachePair $conflict $old $conflictReceipt
    $candidate = Join-Path $fixture 'candidate'
    Write-CachePair $candidate $new $otherReceipt
    Assert-Rejected { Publish-CachePair $cache $candidate $otherReceipt } 'Конфликтующая пара перезаписана.'
    Assert-True ((Read-CachePair $conflict '0.1.37').sha256 -ceq $conflictReceipt.sha256) 'Потерян исходный конфликтующий пакет.'
    Assert-True ([IO.Directory]::Exists($candidate)) 'Подготовленные данные потеряны.'

    # Симулируем отказ атомарной записи: существующий чужой каталог не заменяется.
    $blocked = Join-Path $fixture 'blocked.json'
    Open-SafeDirectory $blocked $true | Out-Null
    [IO.File]::WriteAllText((Join-Path $blocked 'sentinel'), 'keep')
    Assert-Rejected { Write-AtomicJson $blocked @{ schema = 1 } } 'Каталог заменён receipt.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $blocked 'sentinel')) -eq 'keep') 'Потеряны чужие данные.'
    # Синтетическая проверка обслуживания: настоящие функции кэша,
    # только регистрация подменена ожидаемой версией внутри теста.
    $script:fixtureInstalledVersion = '0.3.1'
    $logs = Join-Path $fixture 'retention-logs'
    $retentionReceipts = @{}
    $retentionSources = @{}
    foreach ($number in 1..4) {
        $releaseVersion = "0.3.$number"
        $source = Join-Path $fixture "retention-$number.bin"
        [IO.File]::WriteAllBytes($source, [byte[]]($number..($number + 63)))
        $retentionSources[$releaseVersion] = $source
        $retentionReceipts[$releaseVersion] = New-SetupReceipt $releaseVersion 64 (Get-Sha256 $source) 'github-api'
    }
    function Add-RetentionFixture([string]$root, [string]$releaseVersion) {
        Write-CachePair (Join-Path $root $releaseVersion) $retentionSources[$releaseVersion] $retentionReceipts[$releaseVersion]
    }
    function Assert-RetentionFixture([string]$root, [string[]]$versions) {
        $entries = @([IO.Directory]::EnumerateFileSystemEntries($root))
        Assert-True ($entries.Count -eq $versions.Count) 'Неверное количество сохранённых пар.'
        foreach ($releaseVersion in $versions) {
            $receipt = Read-ExactCachePair (Join-Path $root $releaseVersion) $releaseVersion
            Assert-SameCacheReceipt $receipt $retentionReceipts[$releaseVersion]
        }
    }
    $rolling = Join-Path $fixture 'rolling-cache'
    Open-SafeDirectory $rolling $true | Out-Null
    Add-RetentionFixture $rolling '0.3.1'
    Assert-CacheReady $rolling '0.3.1'
    Add-RetentionFixture $rolling '0.3.2'
    $script:fixtureInstalledVersion = '0.3.2'
    Retire-ConfirmedCachePairs $rolling '0.3.2' $retentionReceipts['0.3.2'] $retentionReceipts['0.3.1']
    Assert-RetentionFixture $rolling @('0.3.1','0.3.2')
    Assert-CacheReady $rolling '0.3.2'
    Add-RetentionFixture $rolling '0.3.3'
    $script:fixtureInstalledVersion = '0.3.3'
    Retire-ConfirmedCachePairs $rolling '0.3.3' $retentionReceipts['0.3.3'] $retentionReceipts['0.3.2']
    Assert-RetentionFixture $rolling @('0.3.2','0.3.3')
    Assert-CacheReady $rolling '0.3.3'
    Add-RetentionFixture $rolling '0.3.4'
    $script:fixtureInstalledVersion = '0.3.4'
    Retire-ConfirmedCachePairs $rolling '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3']
    Assert-RetentionFixture $rolling @('0.3.3','0.3.4')

    # Legacy cap3: admission ничего не удаляет; допускается один переход
    # с полными парами, затем остаются именно current и фактический prior.
    $legacyRoot = Join-Path $fixture 'legacy-cap'
    Open-SafeDirectory $legacyRoot $true | Out-Null
    foreach ($releaseVersion in @('0.3.1','0.3.2','0.3.3')) { Add-RetentionFixture $legacyRoot $releaseVersion }
    Assert-CacheReady $legacyRoot '0.3.3'
    Assert-RetentionFixture $legacyRoot @('0.3.1','0.3.2','0.3.3')
    Assert-Rejected { Assert-CacheReady $legacyRoot '0.3.4' } 'Cap3 без текущей пары допущен.'
    Assert-Rejected { Assert-CacheReady $legacyRoot '0.3.2' } 'Cap3 с будущей парой допущен.'
    Add-RetentionFixture $legacyRoot '0.3.4'
    Assert-Rejected { Assert-CacheReady $legacyRoot '0.3.4' } 'Четыре пары допущены к новому update.'
    # Фактический prior может отличаться от ближайшего по номеру.
    Retire-ConfirmedCachePairs $legacyRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.2']
    Assert-RetentionFixture $legacyRoot @('0.3.2','0.3.4')

    $guardRoot = Join-Path $fixture 'retention-guard'
    Open-SafeDirectory $guardRoot $true | Out-Null
    foreach ($releaseVersion in @('0.3.1','0.3.3','0.3.4')) { Add-RetentionFixture $guardRoot $releaseVersion }
    $script:fixtureInstalledVersion = '0.3.3'
    Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Не совпадающая регистрация допущена.'
    Assert-RetentionFixture $guardRoot @('0.3.1','0.3.3','0.3.4')
    $script:fixtureInstalledVersion = '0.3.4'
    $unknown = Join-Path (Join-Path $guardRoot '0.3.1') 'sentinel.txt'
    [IO.File]::WriteAllText($unknown, 'preserve')
    Assert-Rejected { Assert-CacheReady $guardRoot '0.3.4' } 'Cap3 с неизвестным содержимым допущен.'
    Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Удаление неизвестной записи допущено.'
    Assert-True ([IO.File]::ReadAllText($unknown) -ceq 'preserve') 'Неизвестный sentinel изменён.'
    [IO.File]::Delete($unknown)
    $receiptPath = Join-Path (Join-Path $guardRoot '0.3.1') 'receipt.json'
    [IO.File]::Delete($receiptPath)
    Assert-Rejected { Assert-CacheReady $guardRoot '0.3.4' } 'Cap3 с неполной парой допущен.'
    Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Неполная пара очищена.'
    Assert-True ([IO.File]::Exists((Join-Path (Join-Path $guardRoot '0.3.1') $SetupName))) 'Потерян неполный setup.'
    Write-AtomicJson $receiptPath $retentionReceipts['0.3.1']
    Assert-RetentionFixture $guardRoot @('0.3.1','0.3.3','0.3.4')

    $oldSetupPath = Join-Path (Join-Path $guardRoot '0.3.1') $SetupName
    [IO.File]::WriteAllBytes($oldSetupPath, [byte[]](9..72))
    Assert-Rejected { Assert-CacheReady $guardRoot '0.3.4' } 'Cap3 с неверным SHA допущен.'
    Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Повреждённая пара очищена.'
    Assert-True ([IO.File]::Exists($oldSetupPath)) 'Повреждённая пара не сохранена.'
    [IO.File]::Copy($retentionSources['0.3.1'], $oldSetupPath, $true)
    $wrongPrior = New-SetupReceipt '0.3.3' 64 (Get-Sha256 $retentionSources['0.3.1']) 'github-api'
    Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $wrongPrior } 'Предыдущая пара отличается от подтверждённой транзакции.'
    Assert-RetentionFixture $guardRoot @('0.3.1','0.3.3','0.3.4')

    # Ровно три записи: отказ должен быть по reparse, не по cap4.
    $reparseRoot = Join-Path $fixture 'retention-reparse'
    Open-SafeDirectory $reparseRoot $true | Out-Null
    Add-RetentionFixture $reparseRoot '0.3.3'
    Add-RetentionFixture $reparseRoot '0.3.4'
    $junction = Join-Path $reparseRoot '0.3.1'
    New-Item -ItemType Junction -Path $junction -Target $outside | Out-Null
    Assert-Rejected { Assert-CacheReady $reparseRoot '0.3.4' } 'Junction допущена admission.'
    Assert-Rejected { Retire-ConfirmedCachePairs $reparseRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Junction допущена обслуживанием.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $outside 'sentinel.txt')) -ceq 'preserve') 'Потеряны чужие данные.'
    [IO.Directory]::Delete($junction, $false)
    $junction = $null
    Assert-RetentionFixture $reparseRoot @('0.3.3','0.3.4')

    # Ровно три записи с retirement: неизвестный статус не маскируется cap4.
    $unknownRetirement = Join-Path $reparseRoot ('.retire-0.3.1-0.3.4-0.3.3-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($unknownRetirement) | Out-Null
    [IO.File]::WriteAllText((Join-Path $unknownRetirement 'receipt.json'), '{"partial":true}')
    Assert-Rejected { Assert-CacheReady $reparseRoot '0.3.4' } 'Незавершённый retirement допущен.'
    Assert-Rejected { Retire-ConfirmedCachePairs $reparseRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Незавершённый retirement очищен.'
    Assert-True ([IO.File]::ReadAllText((Join-Path $unknownRetirement 'receipt.json')) -ceq '{"partial":true}') 'Потеряны данные retirement.'
    [IO.File]::Delete((Join-Path $unknownRetirement 'receipt.json'))
    [IO.Directory]::Delete($unknownRetirement, $false)
    Assert-RetentionFixture $reparseRoot @('0.3.3','0.3.4')

    # Заблокированный старый setup: rename может не пройти либо пройти,
    # но unlink не разрешён. В обоих случаях current/prior и полные старые
    # байты остаются; никаких повторных операций.
    $heldOld = [IO.File]::Open((Join-Path (Join-Path $guardRoot '0.3.1') $SetupName), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-Rejected { Retire-ConfirmedCachePairs $guardRoot '0.3.4' $retentionReceipts['0.3.4'] $retentionReceipts['0.3.3'] } 'Заблокированный setup удалён.'
    } finally { $heldOld.Dispose() }
    foreach ($releaseVersion in @('0.3.3','0.3.4')) {
        Assert-SameCacheReceipt (Read-ExactCachePair (Join-Path $guardRoot $releaseVersion) $releaseVersion) $retentionReceipts[$releaseVersion]
    }
    $oldEvidence = @([IO.Directory]::EnumerateDirectories($guardRoot) | Where-Object {
        [IO.Path]::GetFileName($_) -ceq '0.3.1' -or [IO.Path]::GetFileName($_) -cmatch '^\.retire-0\.3\.1-0\.3\.4-0\.3\.3-[a-f0-9]{32}$'
    })
    Assert-True ($oldEvidence.Count -eq 1) 'Потерян заблокированный старый пакет.'
    Assert-SameCacheReceipt (Read-ExactCachePair $oldEvidence[0] '0.3.1') $retentionReceipts['0.3.1']
    if ([IO.Path]::GetFileName($oldEvidence[0]) -cne '0.3.1') {
        Assert-Rejected { Assert-CacheReady $guardRoot '0.3.4' } 'Перенесённый, но не удалённый retirement допущен.'
    }

    # Реальный File.Replace в обоих PowerShell: повторная атомарная запись
    # не оставляет лишних файлов, новый marker доступен, очистка штатная.
    $logs = Join-Path $fixture 'valid-logs'
    Write-FailureMarker '0.1.36'
    $marker = Join-Path $logs 'failed-update-version.txt'
    Assert-True ([IO.File]::ReadAllText($marker) -ceq '0.1.36') 'Не создан marker ошибки.'
    Write-FailureMarker '0.1.37'
    Assert-True ([IO.File]::ReadAllText($marker) -ceq '0.1.37') 'Не заменён marker ошибки.'
    Assert-True (@([IO.Directory]::GetFiles($logs)).Count -eq 1) 'Остались временные файлы marker.'
    Clear-FailureMarker
    Assert-True (![IO.File]::Exists($marker)) 'Не очищен marker ошибки.'
    # Логирование ошибочного каталога не нарушает rollback, а sharing
    # реального FileStream на Windows запрещает изменение открытого setup.
    $logs = Join-Path $fixture 'logs-is-file'
    [IO.File]::WriteAllText($logs, 'keep')
    Write-UpdateLog 'synthetic failure'
    Write-FailureMarker '0.1.36'
    Clear-FailureMarker
    Assert-True ([IO.File]::ReadAllText($logs) -eq 'keep') 'Логирование изменило чужой файл.'
    $held = [IO.File]::Open($old, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        Assert-Rejected { [IO.File]::WriteAllBytes($old, [byte[]](3..66)) } 'Открытый setup допускает запись.'
        Assert-Rejected { [IO.File]::Delete($old) } 'Открытый setup допускает удаление.'
    } finally { $held.Dispose() }
    # На CI проверяем совместимость FileShare.Read с загрузчиком Windows,
    # не запускаем установщик и не трогаем реестр.
    $probe = Join-Path $fixture 'launch-probe.exe'
    [IO.File]::Copy((Join-Path $env:SystemRoot 'System32\cmd.exe'), $probe)
    $probeHandle = [IO.File]::Open($probe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        $info = [Diagnostics.ProcessStartInfo]::new($probe)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.Arguments = '/d /c exit 0'
        $process = [Diagnostics.Process]::Start($info)
        try { Assert-True ($process.WaitForExit(10000) -and $process.ExitCode -eq 0) 'Загрузчик не запускает удерживаемый файл.' }
        finally { $process.Dispose() }
    } finally { $probeHandle.Dispose() }

    # Связь со штатным helper: порядок подготовки, мутации, health и публикации.
    $source = [IO.File]::ReadAllText($path)
    $prepared = $source.IndexOf('Set-TransactionPhase $stage $nonce $previous $Version ''prepared''', [StringComparison]::Ordinal)
    $install = $source.IndexOf('Invoke-Setup $newSetup $newReceipt', [StringComparison]::Ordinal)
    $health = $source.IndexOf('Wait-InstalledHealth $stage $nonce $Version $child', [StringComparison]::Ordinal)
    $publish = $source.IndexOf('Publish-NewCacheAfterHealth $cacheRoot $stage $newReceipt $nonce $child.Id', [StringComparison]::Ordinal)
    Assert-True ($prepared -ge 0 -and $install -ge 0 -and $health -ge 0 -and $publish -ge 0 -and
        $prepared -lt $install -and $install -lt $health -and $health -lt $publish) 'Нарушен порядок транзакции.'
    $invokeAt = $source.IndexOf('function Invoke-Setup(', [StringComparison]::Ordinal)
    Assert-True ($invokeAt -ge 0) 'Не найдена функция Invoke-Setup.'
    $invokeEnd = $source.IndexOf('function Remove-OwnedFiles(', $invokeAt, [StringComparison]::Ordinal)
    Assert-True ($invokeEnd -ge 0 -and $invokeEnd -gt $invokeAt) 'Не найдена граница функции Invoke-Setup.'
    $invoke = $source.Substring($invokeAt, $invokeEnd - $invokeAt)
    $hashAt = $invoke.IndexOf('ComputeHash($verified)', [StringComparison]::Ordinal)
    $startAt = $invoke.IndexOf('[Diagnostics.Process]::Start($info)', [StringComparison]::Ordinal)
    $startedAt = $invoke.IndexOf('$script:started = $true', [StringComparison]::Ordinal)
    $timeoutAt = $invoke.IndexOf('WaitForExit(180000)', [StringComparison]::Ordinal)
    Assert-True ($timeoutAt -ge 0) 'Не найдена граница ожидания installer.'
    $uncertainAt = $invoke.IndexOf('$script:setupUncertain = $true', $timeoutAt, [StringComparison]::Ordinal)
    $killAt = $invoke.IndexOf('taskkill.exe', [StringComparison]::Ordinal)
    Assert-True ($invoke.Contains('[IO.FileShare]::Read') -and $hashAt -ge 0 -and $startAt -ge 0 -and
        $hashAt -lt $startAt) 'Нет проверки удерживаемого setup.'
    Assert-True ($uncertainAt -ge 0 -and $killAt -ge 0 -and $timeoutAt -lt $uncertainAt -and
        $uncertainAt -lt $killAt) 'Timeout не помечен неопределённым до taskkill.'
    Assert-True ($startAt -ge 0 -and $startedAt -ge 0 -and $startAt -lt $startedAt) 'Мутация помечена до подтверждённого запуска installer.'
    Assert-True ($source.Contains('if ($started -and !$setupRunning -and !$setupUncertain -and !$resolved)') -and
        $source.Contains('if ($locked -and $resolved -and !$setupRunning -and !$setupUncertain)') -and
        $source.Contains('$parentExited -and $previousVerified -and !$setupRunning -and !$setupUncertain')) 'Неизвестный timeout не блокирует операции.'
    $commitAt = $source.IndexOf('Set-TransactionPhase $stage $nonce $previous $Version ''committed''', [StringComparison]::Ordinal)
    $commitFlag = $source.IndexOf('$committed = $true', [StringComparison]::Ordinal)
    $cleanupStage = $source.IndexOf('Complete-CommittedStage $cacheRoot $stage $newReceipt $oldReceipt $nonce $child.Id', [StringComparison]::Ordinal)
    $retireAt = $source.IndexOf('Retire-ConfirmedCachePairs $cacheRoot $Version $newReceipt $oldReceipt', [StringComparison]::Ordinal)
    Assert-True ($commitAt -ge 0 -and $commitFlag -ge 0 -and $cleanupStage -ge 0 -and $retireAt -ge 0 -and
        $publish -lt $commitAt -and $commitAt -lt $commitFlag -and $commitFlag -lt $cleanupStage -and
        $cleanupStage -lt $retireAt -and $source.Contains('if ($committed) {') -and
        $source.Contains('$locked -and $resolved -and !$setupRunning -and !$setupUncertain')) 'Обслуживание допускается до подтверждённого commit или cleanup.'
    $restart = $source.IndexOf('if ($parentExited -and $previousVerified', [StringComparison]::Ordinal)
    Assert-True ($restart -ge 0) 'Не найдена ветка повторного запуска.'
    $restartVerified = $source.IndexOf('Assert-InstalledVersion $previous', $restart, [StringComparison]::Ordinal)
    $restartProcess = $source.IndexOf('$oldChild = Start-Process', $restart, [StringComparison]::Ordinal)
    $oldLiveness = $source.IndexOf('$oldChild.WaitForExit(10000)', $restart, [StringComparison]::Ordinal)
    $resolvedAfter = $source.IndexOf('$resolved = $true', $restart, [StringComparison]::Ordinal)
    Assert-True ($restartVerified -ge 0 -and $restartProcess -ge 0 -and $oldLiveness -ge 0 -and $resolvedAfter -ge 0 -and
        $restart -lt $restartVerified -and $restartVerified -lt $restartProcess -and
        $restartProcess -lt $oldLiveness -and $oldLiveness -lt $resolvedAfter) 'Повторный запуск или очистка не подтверждены.'
    Write-Host "Синтетические проверки кэша rollback пройдены ($($PSVersionTable.PSVersion))."
} finally {
    # Только созданная этим тестом папка; junction удаляется отдельно, не рекурсивно.
    if ($junction -and [IO.Directory]::Exists($junction)) { [IO.Directory]::Delete($junction, $false) }
    if ([IO.Directory]::Exists($fixture)) {
        Open-SafeDirectory $fixture $false | Out-Null
        [IO.Directory]::Delete($fixture, $true)
    }
}
