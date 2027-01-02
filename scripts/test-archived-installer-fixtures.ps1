$ErrorActionPreference = 'Stop'
# Verify actual archived legacy bytes on an isolated runner, not historical UI replay.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_REPOSITORY -cne 'rkfsociety/DiskPulse' -or [string]::IsNullOrWhiteSpace($env:RUNNER_TEMP)) {
    throw 'Проверка архивов разрешена только в выделенном Windows runner DiskPulse.'
}
$Product = 'DiskPulse'
$AppId = 'B8E4C7D2-9A3F-4F5B-8C12-6E4A1D9F0B37'
$SetupName = 'DiskPulse-Setup.exe'
$MaxSetupBytes = 536870912L
$repoRoot = Split-Path -Parent $PSScriptRoot
[xml]$props = [IO.File]::ReadAllText((Join-Path $repoRoot 'Directory.Build.props'))
$version = [string]$props.Project.PropertyGroup.Version
$head = & git -C $repoRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать HEAD.' }
$tagCommit = & git -C $repoRoot rev-parse "refs/tags/v$version^{commit}"
if ($LASTEXITCODE -ne 0 -or $tagCommit -cne $head) { throw 'Checkout должен быть точным опубликованным коммитом.' }
$metadata = & gh api "repos/rkfsociety/DiskPulse/releases/latest"
if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить latest.' }
$release = $metadata | ConvertFrom-Json
if ($release.tag_name -cne "v$version" -or $release.draft -ne $false -or $release.prerelease -ne $false) {
    throw 'Latest не соответствует checkout.'
}
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'installed-update.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($name in @('Get-Sha256','Test-StrictVersion','Assert-RegularPath','Open-SafeDirectory','New-SetupReceipt',
    'Assert-SetupBytes','Assert-InstalledFileVersion','Save-BoundedDownload','Save-VerifiedArchiveSetup')) {
    $function = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($function.Count -ne 1) { throw "Нет единственной функции $name." }
    Invoke-Expression $function[0].Extent.Text
}
$runnerRoot = Open-SafeDirectory $env:RUNNER_TEMP $false
$work = Join-Path $runnerRoot ('diskpulse-archive-pins-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { throw 'Каталог fixture уже существует.' }
Open-SafeDirectory $work $true | Out-Null
$pins = ConvertFrom-Json -InputObject ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'rollback-legacy-pins.json')))
if (@($pins.PSObject.Properties).Count -ne 6) { throw 'Отсутствуют обязательные исторические пины.' }
foreach ($entry in $pins.PSObject.Properties) {
    $prior = $entry.Name
    if (!(Test-StrictVersion $prior)) { throw 'Недопустимый исторический пин.' }
    $pin = $entry.Value
    $destination = Join-Path $work ("setup-$prior.exe")
    $receipt = Save-VerifiedArchiveSetup $prior $version $destination
    if ($null -eq $receipt -or $receipt.sha256 -cne $pin.sha256 -or $receipt.byteSize -ne $pin.size) {
        throw "Исторический архив $prior расходится с закреплёнными официальными байтами."
    }
    # Старые официальные sidecar содержат ровно 64 ASCII hex без LF.
    # Восстанавливаем их только после проверки оригинального хеша sidecar.
    $sidecar = "$destination.sha256"
    [IO.File]::WriteAllText($sidecar, [string]$pin.sha256, [Text.Encoding]::ASCII)
    if (([IO.FileInfo]::new($sidecar)).Length -ne 64 -or (Get-Sha256 $sidecar) -ine $pin.sidecarSha256) {
        throw "Sidecar исторического fixture $prior изменён."
    }
    Write-Host "Архив и оригинальный SHA sidecar версии $prior подтверждены."
}
