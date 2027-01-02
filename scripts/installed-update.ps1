param([string]$Product, [string]$AppId, [string]$SetupName, [string]$Executable,
      [string]$Version, [int]$ParentId, [string]$TargetDirectory, [string]$SetupPath)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# Этот миграционный этап относится только к установленному DiskPulse.
if ($Product -cne 'DiskPulse' -or $AppId -cne 'B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37' -or
    $SetupName -cne 'DiskPulse-Setup.exe' -or $Executable -cne 'DiskPulse.exe' -or
    $Version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') { throw 'Некорректные параметры.' }
$target = [IO.Path]::GetFullPath($TargetDirectory).TrimEnd('\')
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$AppId}_is1"
$work = Join-Path ([IO.Path]::GetTempPath()) ($Product + '-setup-' + [Guid]::NewGuid().ToString('N'))
$logs = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ($Product + '\Logs')
# Ошибка диагностического журнала (диск заполнен, недоступен каталог)
# не должна менять решение об откате или прерывать его.
function Write-UpdateLog([string]$message) {
    try {
        Open-SafeDirectory $logs $true | Out-Null
        $log = Join-Path $logs 'installed-update.log'
        $mode = [IO.FileMode]::CreateNew
        if ([IO.File]::Exists($log)) { Assert-RegularPath $log $false; $mode = [IO.FileMode]::Append }
        $bytes = [Text.UTF8Encoding]::new($false).GetBytes("[$([DateTime]::UtcNow.ToString('o'))] $message`r`n")
        $stream = [IO.File]::Open($log, $mode, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    } catch { }
}
# NullString нужен для атомарной замены без резервной копии: PowerShell 5.1
# преобразует обычный $null в пустую строку для string-параметра .NET.
function Write-FailureMarker([string]$failedVersion) {
    try {
        Open-SafeDirectory $logs $true | Out-Null
        $path = Join-Path $logs 'failed-update-version.txt'
        $tempPath = Join-Path $logs ('.failed-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            $bytes = [Text.UTF8Encoding]::new($false).GetBytes($failedVersion)
            $stream = [IO.File]::Open($tempPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
            if ([IO.File]::Exists($path)) { Assert-RegularPath $path $false; [IO.File]::Replace($tempPath, $path, [System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($tempPath, $path) }
        } finally {
            if ([IO.File]::Exists($tempPath)) { Assert-RegularPath $tempPath $false; [IO.File]::Delete($tempPath) }
        }
    } catch { Write-UpdateLog "Не удалось сохранить состояние ошибки: $($_.Exception.Message)" }
}
function Clear-FailureMarker {
    try {
        Open-SafeDirectory $logs $false | Out-Null
        $path = Join-Path $logs 'failed-update-version.txt'
        if ([IO.File]::Exists($path)) { Assert-RegularPath $path $false; [IO.File]::Delete($path) }
    } catch { Write-UpdateLog "Не удалось очистить состояние ошибки: $($_.Exception.Message)" }
}
# Windows PowerShell 5.1 runs on .NET Framework, which lacks IsPathFullyQualified.
function Test-AbsoluteWindowsPath([string]$path) {
    return ![string]::IsNullOrWhiteSpace($path) -and $path -match '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+(?:[\\/]|$))'
}
function Get-Registration {
    $entry = Get-ItemProperty -LiteralPath $key
    $uninstaller = ([string]$entry.UninstallString).Trim('"')
    if (!(Test-AbsoluteWindowsPath $uninstaller) -or
        ![string]::Equals([IO.Path]::GetDirectoryName($uninstaller), $target, [StringComparison]::OrdinalIgnoreCase) -or
        ![IO.File]::Exists($uninstaller) -or [IO.Path]::GetFileName($uninstaller) -notmatch '^unins\d+\.exe$') {
        throw 'Регистрация деинсталлятора не соответствует каталогу.'
    }
    Open-SafeDirectory $target $false | Out-Null
    Assert-RegularPath $uninstaller $false
    return $entry
}
function Get-Sha256([string]$file) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($file)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $sha.Dispose() }
}
# Кэш содержит только один официальный пакет и receipt, имя никогда не берётся из receipt.
$MaxSetupBytes = 536870912L
function Test-StrictVersion([string]$value) {
    [version]$parsed = $null
    return ($value -cmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -and [version]::TryParse($value, [ref]$parsed))
}
function Assert-RegularPath([string]$path, [bool]$directory) {
    $attributes = [IO.File]::GetAttributes($path)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        ((($attributes -band [IO.FileAttributes]::Directory) -ne 0) -ne $directory)) {
        throw 'Ссылка или неподходящий тип файла в каталоге обновлений.'
    }
}
function Open-SafeDirectory([string]$path, [bool]$create) {
    $full = [IO.Path]::GetFullPath($path)
    $chain = [Collections.Generic.Stack[string]]::new()
    $cursor = $full
    while ($cursor) {
        $chain.Push($cursor)
        $parent = [IO.Path]::GetDirectoryName($cursor)
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $cursor) { break }
        $cursor = $parent
    }
    while ($chain.Count -gt 0) {
        $component = $chain.Pop()
        if (![IO.Directory]::Exists($component)) {
            if (!$create) { throw 'Каталог обновлений отсутствует.' }
            [IO.Directory]::CreateDirectory($component) | Out-Null
        }
        Assert-RegularPath $component $true
    }
    return $full
}
function Read-BoundedJson([string]$path) {
    Assert-RegularPath $path $false
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 1 -or $stream.Length -gt 8192) { throw 'Некорректный размер receipt.' }
        $bytes = [byte[]]::new([int]$stream.Length)
        $position = 0
        while ($position -lt $bytes.Length) {
            $count = $stream.Read($bytes, $position, $bytes.Length - $position)
            if ($count -eq 0) { throw 'Неполный receipt.' }
            $position += $count
        }
        $json = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
        # PS5.1 может распаковать одноэлементный JSON-массив в pipeline.
        if (!$json.TrimStart().StartsWith('{', [StringComparison]::Ordinal)) { throw 'Ожидался JSON-объект.' }
        $object = ConvertFrom-Json -InputObject $json
        if ($object -isnot [pscustomobject]) { throw 'Ожидался JSON-объект.' }
        return $object
    } finally { $stream.Dispose() }
}
function Write-AtomicJson([string]$path, $value) {
    $directory = Open-SafeDirectory ([IO.Path]::GetDirectoryName($path)) $false
    $tempPath = Join-Path $directory ('.json-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $bytes = [Text.UTF8Encoding]::new($false, $true).GetBytes(($value | ConvertTo-Json -Compress))
    if ($bytes.Length -lt 1 -or $bytes.Length -gt 8192) { throw 'Некорректный размер receipt.' }
    try {
        $stream = [IO.File]::Open($tempPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        if ([IO.File]::Exists($path)) {
            Assert-RegularPath $path $false
            [IO.File]::Replace($tempPath, $path, [System.Management.Automation.Language.NullString]::Value)
        } else { [IO.File]::Move($tempPath, $path) }
    } finally {
        if ([IO.File]::Exists($tempPath)) { Assert-RegularPath $tempPath $false; [IO.File]::Delete($tempPath) }
    }
}
function New-SetupReceipt([string]$releaseVersion, [long]$size, [string]$hash, [string]$digestSource) {
    return [ordered]@{
        schema = 1; product = $Product; appId = $AppId; setupName = $SetupName
        version = $releaseVersion; byteSize = $size; sha256 = $hash.ToLowerInvariant()
        sourceTag = ('v' + $releaseVersion); assetName = $SetupName; digestSource = $digestSource
    }
}
function Assert-SetupReceipt($receipt, [string]$releaseVersion) {
    $expectedFields = @('schema','product','appId','setupName','version','byteSize','sha256','sourceTag','assetName','digestSource')
    if ($null -eq $receipt -or @($receipt.PSObject.Properties).Count -ne $expectedFields.Count -or
        @($receipt.PSObject.Properties.Name | Where-Object { $_ -cnotin $expectedFields }).Count -ne 0 -or
        @('product','appId','setupName','version','sha256','sourceTag','assetName','digestSource' |
            Where-Object { $receipt.PSObject.Properties[$_].Value -isnot [string] }).Count -ne 0 -or
        ($receipt.schema -isnot [int] -and $receipt.schema -isnot [long]) -or $receipt.schema -ne 1 -or $receipt.product -cne $Product -or $receipt.appId -cne $AppId -or
        $receipt.setupName -cne $SetupName -or $receipt.assetName -cne $SetupName -or
        $receipt.version -cne $releaseVersion -or $receipt.sourceTag -cne "v$releaseVersion" -or
        !(Test-StrictVersion $releaseVersion) -or
        ($receipt.byteSize -isnot [int] -and $receipt.byteSize -isnot [long]) -or
        $receipt.byteSize -lt 1 -or $receipt.byteSize -gt $MaxSetupBytes -or
        [string]$receipt.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
        $receipt.digestSource -cnotin @('github-api','sha256-sidecar')) {
        throw 'Receipt не соответствует продукту, версии или официальному пакету.'
    }
}
function Assert-SetupBytes([string]$file, $receipt) {
    Open-SafeDirectory ([IO.Path]::GetDirectoryName($file)) $false | Out-Null
    Assert-RegularPath $file $false
    if ([IO.FileInfo]::new($file).Length -ne [long]$receipt.byteSize -or
        (Get-Sha256 $file) -ine [string]$receipt.sha256) { throw 'Размер или SHA-256 пакета не совпали с receipt.' }
}
function Copy-SetupBytes([string]$source, [string]$destination, $receipt) {
    Open-SafeDirectory ([IO.Path]::GetDirectoryName($source)) $false | Out-Null
    Assert-RegularPath $source $false
    Open-SafeDirectory ([IO.Path]::GetDirectoryName($destination)) $false | Out-Null
    $sourceStream = [IO.File]::Open($source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($sourceStream.Length -ne [long]$receipt.byteSize -or $sourceStream.Length -gt $MaxSetupBytes) { throw 'Некорректный размер копируемого пакета.' }
        $destinationStream = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $sourceStream.CopyTo($destinationStream); $destinationStream.Flush($true) } finally { $destinationStream.Dispose() }
    } finally { $sourceStream.Dispose() }
    Assert-SetupBytes $destination $receipt
}
function Read-CachePair([string]$directory, [string]$releaseVersion) {
    Open-SafeDirectory $directory $false | Out-Null
    $receipt = Read-BoundedJson (Join-Path $directory 'receipt.json')
    Assert-SetupReceipt $receipt $releaseVersion
    Assert-SetupBytes (Join-Path $directory $SetupName) $receipt
    return $receipt
}
function Copy-CachedSetup([string]$root, [string]$releaseVersion, [string]$destination) {
    if (!(Test-StrictVersion $releaseVersion)) { throw 'Некорректная версия кэша.' }
    $directory = Join-Path $root $releaseVersion
    try {
        $receipt = Read-CachePair $directory $releaseVersion
        Copy-SetupBytes (Join-Path $directory $SetupName) $destination $receipt
        return $receipt
    } catch {
        # Только свой уникальный временный файл; неизвестный cache не исправляем и не удаляем.
        if ([IO.File]::Exists($destination)) { Assert-RegularPath $destination $false; [IO.File]::Delete($destination) }
        return $null
    }
}
function Write-CachePair([string]$directory, [string]$source, $receipt) {
    if ([IO.Directory]::Exists($directory) -or [IO.File]::Exists($directory)) { throw 'Каталог пары уже существует.' }
    Open-SafeDirectory $directory $true | Out-Null
    # Внутренний receipt строится только после проверки официального API/хеша.
    $parsed = ($receipt | ConvertTo-Json -Compress | ConvertFrom-Json)
    Assert-SetupReceipt $parsed ([string]$parsed.version)
    Copy-SetupBytes $source (Join-Path $directory $SetupName) $parsed
    Write-AtomicJson (Join-Path $directory 'receipt.json') $parsed
    Read-CachePair $directory ([string]$parsed.version) | Out-Null
}
function Assert-CacheDestination([string]$root, $receipt) {
    if (!(Test-StrictVersion ([string]$receipt.version))) { throw 'Некорректная версия кэша.' }
    Open-SafeDirectory $root $false | Out-Null
    $destination = Join-Path $root ([string]$receipt.version)
    if ([IO.Directory]::Exists($destination) -or [IO.File]::Exists($destination)) {
        $existing = Read-CachePair $destination ([string]$receipt.version)
        if ([long]$existing.byteSize -ne [long]$receipt.byteSize -or $existing.sha256 -cne $receipt.sha256) {
            throw 'В кэше уже есть другой пакет этой версии; удалять его автоматически нельзя.'
        }
    }
}
function Publish-CachePair([string]$root, [string]$stagedPair, $receipt) {
    Open-SafeDirectory $root $false | Out-Null
    $staged = Read-CachePair $stagedPair ([string]$receipt.version)
    if ($staged.sha256 -cne $receipt.sha256 -or [long]$staged.byteSize -ne [long]$receipt.byteSize) { throw 'Подготовленная пара изменилась.' }
    Assert-CacheDestination $root $receipt
    $destination = Join-Path $root ([string]$receipt.version)
    if (![IO.Directory]::Exists($destination)) {
        # Одна атомарная операция внутри тома: receipt не публикуется отдельно от пакета.
        [IO.Directory]::Move($stagedPair, $destination)
    }
    $published = Read-CachePair $destination ([string]$receipt.version)
    if ($published.sha256 -cne $receipt.sha256 -or [long]$published.byteSize -ne [long]$receipt.byteSize) { throw 'Проверка опубликованной пары не пройдена.' }
}
function Save-BoundedDownload([string]$url, [string]$destination, [long]$expectedSize) {
    if ($expectedSize -lt 1 -or $expectedSize -gt $MaxSetupBytes) { throw 'Некорректный размер установщика.' }
    Add-Type -AssemblyName System.Net.Http
    $client = [Net.Http.HttpClient]::new()
    $client.DefaultRequestHeaders.UserAgent.ParseAdd('PulseFam-InstalledUpdater')
    $timeout = [Threading.CancellationTokenSource]::new(300000)
    try {
        $response = $client.GetAsync($url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $timeout.Token).GetAwaiter().GetResult()
        try {
            $response.EnsureSuccessStatusCode() | Out-Null
            if ($null -ne $response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -ne $expectedSize) {
                throw 'Сервер сообщил другой размер установщика.'
            }
            $sourceStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
            try {
                Open-SafeDirectory ([IO.Path]::GetDirectoryName($destination)) $false | Out-Null
                $destinationStream = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                try {
                    $buffer = [byte[]]::new(81920)
                    [long]$total = 0
                    while (($count = $sourceStream.ReadAsync($buffer, 0, $buffer.Length, $timeout.Token).GetAwaiter().GetResult()) -gt 0) {
                        $total += $count
                        if ($total -gt $expectedSize) { throw 'Установщик превышает ожидаемый размер.' }
                        $destinationStream.Write($buffer, 0, $count)
                    }
                    if ($total -ne $expectedSize) { throw 'Установщик скачан не полностью.' }
                    $destinationStream.Flush($true)
                } finally { $destinationStream.Dispose() }
            } finally { $sourceStream.Dispose() }
        } finally { $response.Dispose() }
    } finally { $timeout.Dispose(); $client.Dispose() }
}
# В новых выпусках точная копия старого setup входит в целевой релиз.
# При отсутствии подтверждённого локального кэша используется только этот
# архив, без зависимости от сохранения исторического GitHub Release.
function Save-VerifiedArchiveSetup([string]$releaseVersion, [string]$archiveReleaseVersion, [string]$destination) {
    if (!(Test-StrictVersion $releaseVersion) -or !(Test-StrictVersion $archiveReleaseVersion) -or
        [version]$releaseVersion -ge [version]$archiveReleaseVersion) { throw 'Некорректная версия архива отката.' }
    $headers = @{ 'User-Agent' = 'PulseFam-InstalledUpdater'; Accept = 'application/vnd.github+json' }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/rkfsociety/$Product/releases/tags/v$archiveReleaseVersion" -Headers $headers -TimeoutSec 60
    $name = "DiskPulse-rollback-$releaseVersion-Setup.exe"
    $url = "https://github.com/rkfsociety/$Product/releases/download/v$archiveReleaseVersion/$name"
    $asset = @($release.assets | Where-Object name -CEQ $name)
    if ($release.tag_name -isnot [string] -or $release.tag_name -cne "v$archiveReleaseVersion" -or
        $release.draft -isnot [bool] -or $release.prerelease -isnot [bool] -or $release.draft -ne $false -or $release.prerelease -ne $false -or
        $null -eq $release.assets -or $release.assets -isnot [array]) { throw 'Некорректный целевой релиз архива.' }
    if ($asset.Count -eq 0) { return $null }
    if ($asset.Count -ne 1 -or $asset[0].name -isnot [string] -or $asset[0].name -cne $name -or
        $asset[0].browser_download_url -isnot [string] -or $asset[0].browser_download_url -cne $url -or
        ($asset[0].size -isnot [int] -and $asset[0].size -isnot [long]) -or
        [long]$asset[0].size -lt 1 -or [long]$asset[0].size -gt $MaxSetupBytes -or
        $asset[0].digest -isnot [string] -or $asset[0].digest -cnotmatch '^sha256:([a-fA-F0-9]{64})$') {
        throw 'Архив точного установщика отката отсутствует или некорректен.'
    }
    # sourceTag сохраняет исходную версию пакета; копию подтверждает GitHub digest.
    # Публикация переносит только ранее верифицированные оригинальные байты.
    $receipt = New-SetupReceipt $releaseVersion ([long]$asset[0].size) ($asset[0].digest.Substring(7)) 'github-api'
    Save-BoundedDownload $url $destination ([long]$receipt.byteSize)
    Assert-SetupBytes $destination $receipt
    Assert-InstalledFileVersion $destination $releaseVersion
    return $receipt
}
function Save-VerifiedSetup([string]$releaseVersion, [string]$destination, [string]$source) {
    if (!(Test-StrictVersion $releaseVersion)) { throw 'Некорректный тег установщика.' }
    $headers = @{ 'User-Agent' = 'PulseFam-InstalledUpdater'; Accept = 'application/vnd.github+json' }
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/rkfsociety/$Product/releases/tags/v$releaseVersion" -Headers $headers -TimeoutSec 60
    $asset = @($release.assets | Where-Object name -CEQ $SetupName)
    $url = "https://github.com/rkfsociety/$Product/releases/download/v$releaseVersion/$SetupName"
    if ($release.tag_name -isnot [string] -or $release.tag_name -cne "v$releaseVersion" -or
        $release.draft -isnot [bool] -or $release.prerelease -isnot [bool] -or $release.draft -ne $false -or $release.prerelease -ne $false -or
        $asset.Count -ne 1 -or $asset[0].name -isnot [string] -or $asset[0].name -cne $SetupName -or
        $asset[0].browser_download_url -isnot [string] -or $asset[0].browser_download_url -cne $url -or
        ($asset[0].size -isnot [int] -and $asset[0].size -isnot [long]) -or
        [long]$asset[0].size -lt 1 -or [long]$asset[0].size -gt $MaxSetupBytes) { throw 'Некорректный установщик релиза.' }
    $digest = $asset[0].digest
    $digestSource = 'github-api'
    if ($digest -is [string] -and $digest -cmatch '^sha256:([a-fA-F0-9]{64})$') { $hash = $Matches[1] }
    else {
        # Все опубликованные установщики DiskPulse имеют отдельный
        # DiskPulse-Setup.exe.sha256 (64 hex). Не подставляем чужой файл.
        if ($null -ne $digest -and ($digest -isnot [string] -or $digest.Length -gt 0)) { throw 'Некорректный digest официального пакета.' }
        $digestSource = 'sha256-sidecar'
        $sumName = $SetupName + '.sha256'
        $sums = @($release.assets | Where-Object name -CEQ $sumName)
        $sumUrl = "https://github.com/rkfsociety/$Product/releases/download/v$releaseVersion/$sumName"
        if ($sums.Count -ne 1 -or $sums[0].name -isnot [string] -or $sums[0].name -cne $sumName -or
            $sums[0].browser_download_url -isnot [string] -or $sums[0].browser_download_url -cne $sumUrl -or
            ($sums[0].size -isnot [int] -and $sums[0].size -isnot [long]) -or
            [long]$sums[0].size -lt 64 -or [long]$sums[0].size -gt 8192) { throw 'Нет контрольной суммы.' }
        $sumDirectory = Open-SafeDirectory ([IO.Path]::GetDirectoryName($destination)) $false
        $sumPath = Join-Path $sumDirectory ('.checksum-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Save-BoundedDownload $sumUrl $sumPath ([long]$sums[0].size)
            Assert-RegularPath $sumPath $false
            $stream = [IO.File]::Open($sumPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                if ($stream.Length -ne [long]$sums[0].size -or $stream.Length -gt 8192) { throw 'Некорректный размер контрольной суммы.' }
                $bytes = [byte[]]::new([int]$stream.Length)
                $position = 0
                while ($position -lt $bytes.Length) {
                    $count = $stream.Read($bytes, $position, $bytes.Length - $position)
                    if ($count -eq 0) { throw 'Неполная контрольная сумма.' }
                    $position += $count
                }
                $content = [Text.UTF8Encoding]::new($false, $true).GetString($bytes).Trim()
            } finally { $stream.Dispose() }
            if ($content -cnotmatch '^[a-fA-F0-9]{64}$') { throw 'Некорректная контрольная сумма DiskPulse.' }
            $hash = $content
        } finally {
            if ([IO.File]::Exists($sumPath)) { Assert-RegularPath $sumPath $false; [IO.File]::Delete($sumPath) }
        }
    }
    $receipt = New-SetupReceipt $releaseVersion ([long]$asset[0].size) $hash $digestSource
    if ($source) { Copy-SetupBytes $source $destination $receipt }
    else {
        Save-BoundedDownload $url $destination ([long]$receipt.byteSize)
        Assert-SetupBytes $destination $receipt
    }
    return $receipt
}
# Подтверждаем только два файла, которые фактически устанавливает DiskPulse.iss.
# Существующий portable-журнал нельзя смешивать с транзакцией Inno.
function Assert-NoPortableTransaction([string]$directory) {
    Open-SafeDirectory $directory $false | Out-Null
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($directory, '.diskpulse-update')) {
        throw 'Обнаружена незавершённая portable-транзакция DiskPulse. Обновление Inno остановлено; данные сохранены.'
    }
}
function Assert-InstalledFileVersion([string]$file, [string]$releaseVersion) {
    Assert-RegularPath $file $false
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    $expected = [version]$releaseVersion
    if ($fileVersion.FileMajorPart -ne $expected.Major -or $fileVersion.FileMinorPart -ne $expected.Minor -or
        $fileVersion.FileBuildPart -ne $expected.Build) { throw "Файл $([IO.Path]::GetFileName($file)) не соответствует версии регистрации." }
}
function Assert-InstalledVersion([string]$releaseVersion) {
    if (!(Test-StrictVersion $releaseVersion) -or [string](Get-Registration).DisplayVersion -cne $releaseVersion) {
        throw 'Регистрация не соответствует ожидаемой версии.'
    }
    Open-SafeDirectory $target $false | Out-Null
    Assert-NoPortableTransaction $target
    Assert-InstalledFileVersion (Join-Path $target $Executable) $releaseVersion
    Assert-InstalledFileVersion (Join-Path $target 'DiskPulse.Helper.exe') $releaseVersion
}
# Для обслуживания недостаточно корректного receipt: пара должна содержать
# ровно два принадлежащих updater регулярных файла, без неизвестных записей.
function Read-ExactCachePair([string]$directory, [string]$releaseVersion) {
    Open-SafeDirectory $directory $false | Out-Null
    $seen = @()
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($directory)) {
        $name = [IO.Path]::GetFileName($entry)
        if ($seen.Count -ge 2 -or $name -cnotin @($SetupName, 'receipt.json') -or $name -cin $seen) {
            throw 'В паре кэша найдена неизвестная запись; обслуживание остановлено.'
        }
        Assert-RegularPath $entry $false
        $seen += $name
    }
    if ($seen.Count -ne 2 -or $SetupName -cnotin $seen -or 'receipt.json' -cnotin $seen) {
        throw 'Пара кэша неполна; обслуживание остановлено.'
    }
    return (Read-CachePair $directory $releaseVersion)
}
function Get-VerifiedCacheInventory([string]$root) {
    Open-SafeDirectory $root $false | Out-Null
    $count = 0
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($root)) {
        $count++
        if ($count -gt 4) { throw 'Превышено защитное ограничение проверяемых пар.' }
        $name = [IO.Path]::GetFileName($entry)
        if (!(Test-StrictVersion $name)) {
            throw 'Найдена незавершённая транзакция, retirement или неизвестная запись; данные сохранены.'
        }
        Assert-RegularPath $entry $true
        $receipt = Read-ExactCachePair $entry $name
        [pscustomobject]@{ version = $name; directory = $entry; receipt = $receipt }
    }
}
function Assert-CacheReady([string]$root, [string]$installedVersion) {
    if (!(Test-StrictVersion $installedVersion)) { throw 'Некорректная текущая версия для кэша.' }
    Open-SafeDirectory $root $true | Out-Null
    $count = 0
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($root)) {
        $count++
        if ($count -gt 3) { throw 'Кэш достиг защитного ограничения; требуется обслуживание.' }
        $name = [IO.Path]::GetFileName($entry)
        if (!(Test-StrictVersion $name)) {
            throw 'Найдена незавершённая транзакция, retirement или неизвестная запись; данные сохранены.'
        }
        Assert-RegularPath $entry $true
    }
    # Старые клиенты могли накопить три пары. До мутации ничего не удаляем:
    # допускаем один следующий update только при полном доказательстве владения
    # всеми тремя парами и наличии точной текущей версии. Для обычных 0..2
    # сохраняется прежний fallback официального релиза при отсутствии/порче receipt.
    if ($count -eq 3) {
        $inventory = @(Get-VerifiedCacheInventory $root)
        if ($inventory.Count -ne 3 -or @($inventory | Where-Object version -CEQ $installedVersion).Count -ne 1 -or
            @($inventory | Where-Object { [version]$_.version -gt [version]$installedVersion }).Count -ne 0) {
            throw 'Три пары кэша не подтверждены как текущая и более старые; обслуживание остановлено.'
        }
    }
}
function Assert-SameCacheReceipt($actual, $expected) {
    if ($actual.version -cne $expected.version -or $actual.sha256 -cne $expected.sha256 -or
        [long]$actual.byteSize -ne [long]$expected.byteSize) {
        throw 'Проверенная пара кэша изменилась; обслуживание остановлено.'
    }
}
function Assert-RetainedCachePairs([string]$root, [string]$currentVersion, $currentReceipt, $previousReceipt) {
    Assert-InstalledVersion $currentVersion
    $current = Read-ExactCachePair (Join-Path $root $currentVersion) $currentVersion
    $priorVersion = [string]$previousReceipt.version
    $prior = Read-ExactCachePair (Join-Path $root $priorVersion) $priorVersion
    Assert-SameCacheReceipt $current $currentReceipt
    Assert-SameCacheReceipt $prior $previousReceipt
}
function Retire-ConfirmedCachePairs([string]$root, [string]$currentVersion, $currentReceipt, $previousReceipt) {
    # Вызывается исключительно после действительного ACK, committed и штатной
    # очистки stage, под тем же mutex. Не применяется при rollback/тайм-ауте.
    $priorVersion = [string]$previousReceipt.version
    if (!(Test-StrictVersion $currentVersion) -or !(Test-StrictVersion $priorVersion) -or
        $currentReceipt.version -cne $currentVersion -or [version]$priorVersion -ge [version]$currentVersion) {
        throw 'Некорректные версии подтверждённого обслуживания.'
    }
    $root = Open-SafeDirectory $root $false
    # Сначала полный ограниченный осмотр; ни одного удаления при неизвестной
    # или неполной паре, неожиданном stage или версии новее текущей.
    $inventory = @(Get-VerifiedCacheInventory $root)
    if (@($inventory | Where-Object { [version]$_.version -gt [version]$currentVersion }).Count -ne 0) {
        throw 'Найдена версия новее установленной; обслуживание остановлено.'
    }
    Assert-RetainedCachePairs $root $currentVersion $currentReceipt $previousReceipt
    foreach ($entry in $inventory) {
        if ($entry.version -cin @($currentVersion, $priorVersion)) { continue }
        # До каждого rename повторно подтверждаем реальную регистрацию,
        # обе сохраняемые пары и точные байты кандидата.
        Assert-RetainedCachePairs $root $currentVersion $currentReceipt $previousReceipt
        $candidate = Read-ExactCachePair $entry.directory ([string]$entry.version)
        Assert-SameCacheReceipt $candidate $entry.receipt
        $retiredName = '.retire-' + $entry.version + '-' + $currentVersion + '-' + $priorVersion + '-' + [Guid]::NewGuid().ToString('N')
        $retired = Join-Path $root $retiredName
        # Один rename на том же томе, не перезаписывать, не следовать ссылкам.
        # При сбое имя и оставшиеся байты сохраняются. Следующий updater
        # явно отклоняет любой retirement; автоматического reconcile здесь нет.
        if ([IO.Directory]::Exists($retired) -or [IO.File]::Exists($retired)) { throw 'Каталог retirement уже существует.' }
        [IO.Directory]::Move([string]$entry.directory, $retired)
        $moved = Read-ExactCachePair $retired ([string]$entry.version)
        Assert-SameCacheReceipt $moved $candidate
        $setup = Join-Path $retired $SetupName
        $receiptPath = Join-Path $retired 'receipt.json'
        Assert-RegularPath $setup $false
        Assert-RegularPath $receiptPath $false
        # Если unlink setup или receipt не удастся, оставляем retirement.
        [IO.File]::Delete($setup)
        [IO.File]::Delete($receiptPath)
        [IO.Directory]::Delete($retired, $false)
        Write-UpdateLog "Устаревшая подтверждённая локальная пара $($entry.version) удалена; сохранены $currentVersion и $priorVersion."
    }
}
function Set-TransactionPhase([string]$stage, [string]$nonce, [string]$previousVersion, [string]$newVersion, [string]$phase) {
    if ($nonce -cnotmatch '^[a-f0-9]{32}$' -or !(Test-StrictVersion $previousVersion) -or !(Test-StrictVersion $newVersion) -or
        $phase -cnotin @('prepared','installing','validating','committed','rolled_back') -or
        [IO.Path]::GetFileName($stage) -cne ".stage-$nonce") { throw 'Некорректная транзакция.' }
    Open-SafeDirectory $stage $false | Out-Null
    Write-AtomicJson (Join-Path $stage 'transaction.json') ([ordered]@{
        schema = 1; product = $Product; appId = $AppId; setupName = $SetupName
        version = $newVersion; previousVersion = $previousVersion; nonce = $nonce; phase = $phase
    })
}
function Test-HealthReceipt([string]$stage, [string]$nonce, [string]$newVersion, [int]$processId) {
    Open-SafeDirectory $stage $false | Out-Null
    $path = Join-Path $stage 'healthy.json'
    if (![IO.File]::Exists($path)) { return $false }
    $ack = Read-BoundedJson $path
    $fields = @('schema','product','appId','version','nonce','pid')
    if ($null -eq $ack -or @($ack.PSObject.Properties).Count -ne $fields.Count -or
        @($ack.PSObject.Properties.Name | Where-Object { $_ -cnotin $fields }).Count -ne 0 -or
        @('product','appId','version','nonce' | Where-Object { $ack.PSObject.Properties[$_].Value -isnot [string] }).Count -ne 0 -or
        ($ack.schema -isnot [int] -and $ack.schema -isnot [long]) -or
        ($ack.pid -isnot [int] -and $ack.pid -isnot [long]) -or
        $ack.schema -ne 1 -or $ack.product -cne $Product -or $ack.appId -cne $AppId -or
        $ack.version -cne $newVersion -or $ack.nonce -cne $nonce -or
        $ack.pid -ne $processId -or $processId -le 0) { throw 'Подтверждение запуска не относится к новому процессу.' }
    return $true
}
function Publish-NewCacheAfterHealth([string]$root, [string]$stage, $receipt, [string]$nonce, [int]$processId) {
    if ($nonce -cnotmatch '^[a-f0-9]{32}$' -or
        ![string]::Equals([IO.Path]::GetFullPath($stage), [IO.Path]::GetFullPath((Join-Path $root ".stage-$nonce")), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Некорректный каталог подтверждения.'
    }
    Open-SafeDirectory $stage $false | Out-Null
    $request = Read-BoundedJson (Join-Path $stage 'transaction.json')
    $fields = @('schema','product','appId','setupName','version','previousVersion','nonce','phase')
    if ($null -eq $request -or @($request.PSObject.Properties).Count -ne $fields.Count -or
        @($request.PSObject.Properties.Name | Where-Object { $_ -cnotin $fields }).Count -ne 0 -or
        @('product','appId','setupName','version','previousVersion','nonce','phase' |
            Where-Object { $request.PSObject.Properties[$_].Value -isnot [string] }).Count -ne 0 -or
        ($request.schema -isnot [int] -and $request.schema -isnot [long]) -or
        $request.schema -ne 1 -or $request.product -cne $Product -or
        $request.appId -cne $AppId -or $request.setupName -cne $SetupName -or
        $request.version -cne $receipt.version -or $request.nonce -cne $nonce -or
        !(Test-StrictVersion $request.previousVersion) -or [version]$request.previousVersion -ge [version]$request.version -or
        $request.phase -cne 'validating' -or
        !(Test-HealthReceipt $stage $nonce ([string]$receipt.version) $processId)) {
        throw 'Новый кэш нельзя опубликовать без подтверждённого запуска.'
    }
    Publish-CachePair $root (Join-Path $stage 'new-pair') $receipt
}
function Wait-InstalledHealth([string]$stage, [string]$nonce, [string]$newVersion, $child) {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($child.HasExited) { throw 'Новая версия завершилась при запуске.' }
        if (Test-HealthReceipt $stage $nonce $newVersion $child.Id) {
            if ($child.HasExited) { throw 'Новый процесс завершился после подтверждения.' }
            return
        }
        Start-Sleep -Milliseconds 200
    }
    throw 'Новая версия не подтвердила запуск интерфейса.'
}
function Remove-OwnPair([string]$directory) {
    if (![IO.Directory]::Exists($directory)) { return }
    Open-SafeDirectory $directory $false | Out-Null
    $entries = @([IO.Directory]::EnumerateFileSystemEntries($directory))
    foreach ($entry in $entries) {
        if ([IO.Path]::GetFileName($entry) -cnotin @($SetupName, 'receipt.json')) { throw 'Неизвестный файл сохранён.' }
        Assert-RegularPath $entry $false
    }
    foreach ($entry in $entries) { [IO.File]::Delete($entry) }
    [IO.Directory]::Delete($directory, $false)
}
function Remove-ResolvedStage([string]$stage, [string]$nonce) {
    if ([IO.Path]::GetFileName($stage) -cne ".stage-$nonce" -or $nonce -cnotmatch '^[a-f0-9]{32}$') { throw 'Некорректный каталог транзакции.' }
    Open-SafeDirectory $stage $false | Out-Null
    $entries = @([IO.Directory]::EnumerateFileSystemEntries($stage))
    foreach ($entry in $entries) {
        $name = [IO.Path]::GetFileName($entry)
        if ($name -cin @('new-pair','previous-pair')) { Assert-RegularPath $entry $true }
        elseif ($name -cin @('transaction.json','healthy.json')) { Assert-RegularPath $entry $false }
        else { throw 'Неизвестный файл транзакции сохранён.' }
    }
    Remove-OwnPair (Join-Path $stage 'new-pair')
    Remove-OwnPair (Join-Path $stage 'previous-pair')
    foreach ($name in @('transaction.json','healthy.json')) {
        $entry = Join-Path $stage $name
        if ([IO.File]::Exists($entry)) { Assert-RegularPath $entry $false; [IO.File]::Delete($entry) }
    }
    [IO.Directory]::Delete($stage, $false)
}
function Assert-CommittedStageJournal([string]$root, [string]$stage, [string]$currentVersion, [string]$priorVersion, [string]$nonce, [int]$processId) {
    if ($nonce -cnotmatch '^[a-f0-9]{32}$' -or $processId -le 0 -or
        !(Test-StrictVersion $currentVersion) -or !(Test-StrictVersion $priorVersion) -or
        [version]$priorVersion -ge [version]$currentVersion -or
        ![string]::Equals([IO.Path]::GetFullPath($stage), [IO.Path]::GetFullPath((Join-Path $root ".stage-$nonce")), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Некорректный каталог завершённой транзакции.'
    }
    Open-SafeDirectory $stage $false | Out-Null
    $request = Read-BoundedJson (Join-Path $stage 'transaction.json')
    $fields = @('schema','product','appId','setupName','version','previousVersion','nonce','phase')
    if ($null -eq $request -or @($request.PSObject.Properties).Count -ne $fields.Count -or
        @($request.PSObject.Properties.Name | Where-Object { $_ -cnotin $fields }).Count -ne 0 -or
        @('product','appId','setupName','version','previousVersion','nonce','phase' |
            Where-Object { $request.PSObject.Properties[$_].Value -isnot [string] }).Count -ne 0 -or
        ($request.schema -isnot [int] -and $request.schema -isnot [long]) -or $request.schema -ne 1 -or
        $request.product -cne $Product -or $request.appId -cne $AppId -or $request.setupName -cne $SetupName -or
        $request.version -cne $currentVersion -or $request.previousVersion -cne $priorVersion -or
        $request.nonce -cne $nonce -or $request.phase -cne 'committed' -or
        !(Test-HealthReceipt $stage $nonce $currentVersion $processId)) {
        throw 'Завершённая транзакция или подтверждение запуска не совпадают; данные сохранены.'
    }
}
function Complete-CommittedStage([string]$root, [string]$stage, $currentReceipt, $previousReceipt, [string]$nonce, [int]$processId) {
    $currentVersion = [string]$currentReceipt.version
    $priorVersion = [string]$previousReceipt.version
    Assert-CommittedStageJournal $root $stage $currentVersion $priorVersion $nonce $processId
    # Нельзя удалять stage, пока реально установленная версия и обе
    # опубликованные пары не подтверждены теми же receipt текущей операции.
    Assert-RetainedCachePairs $root $currentVersion $currentReceipt $previousReceipt
    foreach ($pair in @(@{ name = 'new-pair'; receipt = $currentReceipt }, @{ name = 'previous-pair'; receipt = $previousReceipt })) {
        $path = Join-Path $stage $pair.name
        if ([IO.Directory]::Exists($path) -or [IO.File]::Exists($path)) {
            $actual = Read-ExactCachePair $path ([string]$pair.receipt.version)
            Assert-SameCacheReceipt $actual $pair.receipt
        }
    }
    # Повторно читаем bounded journal и ACK прямо перед cleanup, после
    # хеширования пакетов. Не переиздаём receipt и не запускаем другой installer.
    Assert-InstalledVersion $currentVersion
    Assert-CommittedStageJournal $root $stage $currentVersion $priorVersion $nonce $processId
    Remove-ResolvedStage $stage $nonce
}
function Invoke-Setup([string]$file, $receipt, [bool]$isNew) {
    Open-SafeDirectory ([IO.Path]::GetDirectoryName($file)) $false | Out-Null
    Assert-RegularPath $file $false
    # Один открытый дескриптор без sharing на запись/удаление держится
    # от вычисления хеша до завершения запущенного Inno Setup.
    $verified = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($verified.Length -ne [long]$receipt.byteSize -or $verified.Length -lt 1 -or $verified.Length -gt $MaxSetupBytes) {
            throw 'Размер запускаемого установщика изменился.'
        }
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($sha.ComputeHash($verified)).Replace('-', '') }
        finally { $sha.Dispose() }
        if ($actual -ine [string]$receipt.sha256) { throw 'SHA-256 запускаемого установщика изменился.' }
        $info = [Diagnostics.ProcessStartInfo]::new($file)
        $info.UseShellExecute = $false
        $info.Arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="' + $target + '"'
        try { $process = [Diagnostics.Process]::Start($info) }
        catch { $script:setupUncertain = $true; throw }
        if ($null -eq $process) { $script:setupUncertain = $true; throw 'Запуск установщика не подтверждён.' }
        if ($isNew) { $script:started = $true }
        $script:setupRunning = $true
        try {
            if (!$process.WaitForExit(180000)) {
                # Даже успешный taskkill не доказывает завершение всех
                # дочерних операций Inno. Не запускать второй installer.
                $script:setupUncertain = $true
                & taskkill.exe /PID $process.Id /T /F | Out-Null
                if ($LASTEXITCODE -ne 0 -or !$process.WaitForExit(10000)) { throw 'Установщик продолжает работать.' }
                $script:setupRunning = $false
                throw 'Истекло время установки; состояние неизвестно, автоматическое восстановление остановлено.'
            }
            $script:setupRunning = $false
            if ($process.ExitCode -ne 0) { throw "Код установки $($process.ExitCode)." }
        } finally { $process.Dispose() }
    } finally { $verified.Dispose() }
}
# Служебные каталоги удаляются только по известным именам, не рекурсивно.
function Remove-OwnedFiles([string]$directory, [string[]]$names) {
    if (![IO.Directory]::Exists($directory)) { return }
    Open-SafeDirectory $directory $false | Out-Null
    $entries = @([IO.Directory]::EnumerateFileSystemEntries($directory))
    foreach ($entry in $entries) {
        if ([IO.Path]::GetFileName($entry) -cnotin $names) { throw 'Неизвестный временный файл сохранён.' }
        Assert-RegularPath $entry $false
    }
    foreach ($entry in $entries) { [IO.File]::Delete($entry) }
    [IO.Directory]::Delete($directory, $false)
}
$started = $false
$child = $null
$setupRunning = $false
$setupUncertain = $false
$parentExited = $false
$previousVerified = $false
$resolved = $false
$committed = $false
$rollbackVerified = $false
$stage = $null
$nonce = [Guid]::NewGuid().ToString('N')
$mutex = [Threading.Mutex]::new($false, "Local\PulseFam-Inno-$Product")
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Обновление уже выполняется.' }
    $parent = Get-Process -Id $ParentId -ErrorAction SilentlyContinue
    if ($parent -and !$parent.WaitForExit(60000)) { throw 'Приложение не завершилось.' }
    $parentExited = $true
    Write-UpdateLog "Основной процесс завершён. Проверяю регистрацию и готовлю установщики."
    $previous = [string](Get-Registration).DisplayVersion
    if (!(Test-StrictVersion $previous)) { throw 'Некорректная версия установки.' }
    Assert-InstalledVersion $previous
    $previousVerified = $true
    if (!(Test-StrictVersion $Version) -or [version]$Version -le [version]$previous) { throw 'Некорректная версия обновления.' }
    $cacheRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DiskPulse\Updates\rollback-v1'
    Assert-CacheReady $cacheRoot $previous
    Open-SafeDirectory $work $true | Out-Null
    $oldSetup = Join-Path $work 'previous.exe'
    $newSetup = Join-Path $work 'new.exe'
    $oldReceipt = Copy-CachedSetup $cacheRoot $previous $oldSetup
    if ($null -eq $oldReceipt) {
        # Архив строго предыдущей версии из точного целевого выпуска.
        $oldReceipt = Save-VerifiedArchiveSetup $previous $Version $oldSetup
        if ($null -eq $oldReceipt) {
            # Только отсутствие точного архива допускает официальный старый релиз.
            # Некорректные метаданные/байты архива не скрываются fallback.
            $oldReceipt = Save-VerifiedSetup $previous $oldSetup
            Write-UpdateLog "Предыдущий установщик получен из официального релиза и проверен."
        } else {
            Write-UpdateLog "Предыдущий установщик получен из точного архива целевого релиза и проверен."
        }
    } else { Write-UpdateLog "Предыдущий установщик проверен из локального кэша." }
    $newReceipt = Save-VerifiedSetup $Version $newSetup $SetupPath
    Assert-CacheDestination $cacheRoot $newReceipt
    # Обе пары и журнал создаются до первого изменения установки.
    $stage = Join-Path $cacheRoot ".stage-$nonce"
    Open-SafeDirectory $stage $true | Out-Null
    $previousPair = Join-Path $stage 'previous-pair'
    $newPair = Join-Path $stage 'new-pair'
    Write-CachePair $previousPair $oldSetup $oldReceipt
    Write-CachePair $newPair $newSetup $newReceipt
    Set-TransactionPhase $stage $nonce $previous $Version 'prepared'
    # Текущий ранее запущенный продукт и регистрация уже проверены.
    # Можно сохранить его подтверждённую пару, но не перезаписывать неизвестную.
    $oldDestination = Join-Path $cacheRoot $previous
    if (![IO.Directory]::Exists($oldDestination) -and ![IO.File]::Exists($oldDestination)) {
        Publish-CachePair $cacheRoot $previousPair $oldReceipt
    }
    Assert-InstalledVersion $previous
    Assert-SetupBytes $oldSetup $oldReceipt
    Assert-SetupBytes $newSetup $newReceipt
    Set-TransactionPhase $stage $nonce $previous $Version 'installing'
    Write-UpdateLog "Запускаю Inno Setup для $Version."
    Invoke-Setup $newSetup $newReceipt $true
    Assert-InstalledVersion $Version
    Write-UpdateLog "Регистрация и файл подтверждены: $Version."
    Set-TransactionPhase $stage $nonce $previous $Version 'validating'
    $child = Start-Process -FilePath (Join-Path $target $Executable) -ArgumentList @('--installed-update-ack', $nonce) -PassThru
    Wait-InstalledHealth $stage $nonce $Version $child
    Assert-InstalledVersion $Version
    if ($child.HasExited) { throw 'Новый процесс завершился до фиксации обновления.' }
    # Новый receipt становится доступен только после подтверждения реального UI.
    Publish-NewCacheAfterHealth $cacheRoot $stage $newReceipt $nonce $child.Id
    Set-TransactionPhase $stage $nonce $previous $Version 'committed'
    $resolved = $true
    $committed = $true
    Write-UpdateLog "Обновление $previous -> $Version завершено, подтверждён новый процесс PID $($child.Id)."
    Clear-FailureMarker
} catch {
    Write-UpdateLog "Ошибка: $($_.Exception.Message)"
    if ($locked -and $parentExited) {
        Write-FailureMarker $Version
    }
    if (!$started -and !$stage) { $resolved = $true }
    if ($started -and !$setupRunning -and !$setupUncertain -and !$resolved) {
        try {
            if ($child -and !$child.HasExited) {
                $child.Kill()
                if (!$child.WaitForExit(10000)) { throw 'Новый процесс ещё работает; восстановление не запущено.' }
            }
            Assert-SetupBytes $oldSetup $oldReceipt
            Invoke-Setup $oldSetup $oldReceipt $false
            Assert-InstalledVersion $previous
            $rollbackVerified = $true
            Write-UpdateLog "Регистрация и файл версии $previous восстановлены; запуск ещё не подтверждён."
        } catch { Write-UpdateLog "Ошибка восстановления; транзакция сохранена: $($_.Exception.Message)" }
    }
    if ($parentExited -and $previousVerified -and !$setupRunning -and !$setupUncertain -and (!$started -or $rollbackVerified)) {
        try {
            # Не запускаем путь из параметров, если регистрация или версия не подтверждены.
            Assert-InstalledVersion $previous
            $oldChild = Start-Process -FilePath (Join-Path $target $Executable) -PassThru
            try {
                # Старые версии не поддерживают новый ACK. Проверяем только
                # ограниченное наблюдение жизни процесса, не выдавая это за UI health.
                if ($oldChild.WaitForExit(10000)) { throw 'Предыдущий процесс завершился при запуске.' }
                Assert-InstalledVersion $previous
                if ($rollbackVerified) {
                    Set-TransactionPhase $stage $nonce $previous $Version 'rolled_back'
                    Write-UpdateLog "Старая версия $previous восстановлена; процесс оставался жив 10 секунд (UI ACK недоступен)."
                } else { Write-UpdateLog "Предыдущий процесс оставался жив 10 секунд." }
                $resolved = $true
            } finally { $oldChild.Dispose() }
        } catch {
            if ($stage) { $resolved = $false }
            Write-UpdateLog "Запуск предыдущей версии не подтверждён; транзакция сохранена: $($_.Exception.Message)"
        }
    }
    exit 1
} finally {
    # Не очищаем неизвестное состояние и не освобождаем проверенные rollback-байты до
    # завершения установки/отката. Не предпринимаем повторный installer автоматически.
    if ($locked -and $resolved -and !$setupRunning -and !$setupUncertain) {
        try {
            if ($committed) {
                try {
                    if (!$stage -or !$child -or ![IO.Directory]::Exists($stage)) { throw 'Каталог подтверждённой транзакции или процесс отсутствуют; обслуживание остановлено.' }
                    Complete-CommittedStage $cacheRoot $stage $newReceipt $oldReceipt $nonce $child.Id
                    Retire-ConfirmedCachePairs $cacheRoot $Version $newReceipt $oldReceipt
                } catch { Write-UpdateLog "Обслуживание локального кэша остановлено; служебные данные сохранены: $($_.Exception.Message)"; throw }
            } elseif ($stage -and [IO.Directory]::Exists($stage)) {
                Remove-ResolvedStage $stage $nonce
            }
            Remove-OwnedFiles $work @('previous.exe','new.exe')
            $helper = [IO.Path]::GetDirectoryName($PSCommandPath)
            if ([IO.Path]::GetDirectoryName($helper) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
                [IO.Path]::GetFileName($helper) -cmatch '^DiskPulse-updater-[a-f0-9]{32}$') {
                Remove-OwnedFiles $helper @($SetupName, 'installed-update.ps1')
            }
        } catch { Write-UpdateLog "Временные данные сохранены: $($_.Exception.Message)" }
    }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
