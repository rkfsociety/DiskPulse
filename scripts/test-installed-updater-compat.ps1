$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run with Windows PowerShell 5.1.' }
$path = Join-Path $PSScriptRoot 'installed-update.ps1'
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
foreach ($name in @('Test-AbsoluteWindowsPath', 'Get-Sha256')) {
    $functions = @($ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false))
    if ($functions.Count -ne 1) { throw "Missing function $name" }
    Invoke-Expression $functions[0].Extent.Text
}
foreach ($value in @('C:\Users\test\unins000.exe', '\\server\share\unins000.exe')) {
    if (!(Test-AbsoluteWindowsPath $value)) { throw "Rejected absolute path $value" }
}
foreach ($value in @('', 'C:relative', '\relative', 'relative.exe')) {
    if (Test-AbsoluteWindowsPath $value) { throw "Accepted relative path $value" }
}
$temp = [IO.Path]::GetTempFileName()
try {
    [IO.File]::WriteAllBytes($temp, [Text.Encoding]::ASCII.GetBytes('abc'))
    if ((Get-Sha256 $temp) -ne 'BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD') {
        throw 'SHA-256 mismatch.'
    }
} finally { [IO.File]::Delete($temp) }
Write-Host 'Windows PowerShell updater compatibility checks passed.'
