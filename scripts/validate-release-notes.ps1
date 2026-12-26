param(
    [Parameter(Mandatory)][string]$Product,
    [Parameter(Mandatory)][string]$Version,
    [string]$NotesDirectory = (Join-Path $PSScriptRoot '../release-notes'),
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-ReleaseNotes([string]$Body, [string]$ExpectedProduct, [string]$ExpectedVersion) {
    $normalized = $Body.Replace("`r`n", "`n")
    if ($normalized.Replace("`n", "") -match '[\p{Cc}\p{Cf}]') {
        throw 'В описании недопустимы управляющие символы, табуляция или скрытое форматирование.'
    }
    $lines = $normalized.Split("`n")
    if ($lines.Count -lt 3 -or $lines[0] -cne "# $ExpectedProduct $ExpectedVersion") {
        throw 'Заголовок описания не соответствует продукту и версии.'
    }
    $sections = @('## Что нового', '## Что исправлено', '## Важно')
    $seen = @{}
    $current = $null
    foreach ($line in $lines[1..($lines.Count - 1)]) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if ($sections -ccontains $line) {
            if ($seen.ContainsKey($line)) { throw "Повтор раздела: $line" }
            $current = $line
            $seen[$current] = 0
            continue
        }
        if ($null -eq $current -or $line -cnotmatch '^- \S.{5,}$' -or
            $line -cnotmatch '[А-Яа-яЁё]' -or $line.TrimEnd() -cne $line) {
            throw 'В описании допустимы только заголовки разделов и содержательные пункты списка на русском языке.'
        }
        $seen[$current]++
    }
    if (!$seen.ContainsKey('## Что нового') -and !$seen.ContainsKey('## Что исправлено')) {
        throw "Нет раздела «Что нового» или «Что исправлено»."
    }
    foreach ($section in $seen.Keys) {
        if ($seen[$section] -lt 1) { throw "Пустой раздел: $section" }
    }
}

if ($Product -cnotmatch '^[A-Za-z][A-Za-z0-9]{0,31}$' -or
    $Version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
    throw 'Некорректный продукт или версия.'
}

if ($SelfTest) {
    $ok = "# $Product $Version`n`n## Что нового`n- Добавлен полезный элемент интерфейса NetPulse.`n"
    Assert-ReleaseNotes $ok $Product $Version
    Assert-ReleaseNotes "# $Product $Version`n## Что исправлено`n- Исправлена обработка ошибки." $Product $Version
    foreach ($bad in @(
        "# $Product 99.99.99`n## Что нового`n- Добавлена новая функция.",
        "# $Product $Version`n## Что нового`n",
        "# $Product $Version`n## Важно`n- Требуется перезапуск.",
        "# $Product $Version`n## Что нового`n- Не пустой пункт.`n## Что нового`n- Другой пункт.",
        "# $Product $Version`n## Что исправлено`n- Исправлено.`n## Важно",
        "# $Product $Version`n## Что нового`n<iframe src='bad'></iframe>",
        "# $Product $Version`n## Что нового`n- Added module settings.",
        "# $Product $Version`n## Что нового`n- Скрытый $([char]0x202E) символ.",
        "# $Product $Version`n## Что нового`n- Пункт с`tтабуляцией."
    )) {
        $rejected = $false
        try { Assert-ReleaseNotes $bad $Product $Version } catch { $rejected = $true }
        if (!$rejected) { throw 'Проверка приняла некорректное описание.' }
    }
    Write-Host 'Синтетические проверки описания релиза пройдены.'
}

$path = Join-Path $NotesDirectory "$Version.md"
$file = Get-Item -LiteralPath $path
if ($file.PSIsContainer -or $file.Length -lt 1 -or $file.Length -gt 16384) {
    throw "Недопустимый размер файла описания: $path"
}
$body = [Text.UTF8Encoding]::new($false, $true).GetString([IO.File]::ReadAllBytes($file.FullName))
Assert-ReleaseNotes $body $Product $Version
Write-Host "Описание $Product $Version проверено."
