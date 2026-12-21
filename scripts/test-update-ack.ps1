param([Parameter(Mandatory)][string]$Product, [Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('pulse-ack-test-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null
$source = Join-Path $root 'source'
[IO.Directory]::CreateDirectory($source) | Out-Null
$target = Join-Path $root $Executable
$transaction = Join-Path $root ('.' + $Product + '-update')
$script = Join-Path $PSScriptRoot 'apply-update.ps1'
$child = $null
try {
    $code = @'
using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
class TestApp {
    static void Main(string[] args) {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        if (args.Length != 2 || args[0] != "--update-ack") return;
        string tx = Path.Combine(root, ".PRODUCT-update");
        File.WriteAllText(Path.Combine(tx, "healthy"), args[1]);
        File.WriteAllText(Path.Combine(root, "pid"), Process.GetCurrentProcess().Id.ToString());
        Thread.Sleep(30000);
    }
}
'@
    $code = $code.Replace('PRODUCT', $Product)
    $cs = Join-Path $root 'test.cs'
    $compiler = Join-Path $root 'compile.ps1'
    [IO.File]::WriteAllText($cs, $code)
    [IO.File]::WriteAllText($compiler, 'param($Source, $Output) Add-Type -TypeDefinition (Get-Content -LiteralPath $Source -Raw) -OutputAssembly $Output -OutputType ConsoleApplication')
    & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $compiler -Source $cs -Output (Join-Path $source $Executable)
    if ($LASTEXITCODE -ne 0) { throw 'Компиляция тестового приложения не удалась.' }
    [IO.File]::Copy("$env:WINDIR\System32\where.exe", $target)
    $log = Join-Path $root 'log'
    if ($Product -eq 'DiskPulse') {
        $helper = Join-Path $source 'DiskPulse.Helper.exe'
        [IO.File]::Copy("$env:WINDIR\System32\hostname.exe", $helper)
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script -TargetPath $target -PackagePath (Join-Path $source $Executable) -AppHash (Get-FileHash (Join-Path $source $Executable)).Hash -HelperHash (Get-FileHash $helper).Hash -LogPath $log
    } else {
        $manifest = Join-Path $root 'manifest.json'
        $entry = @{ Path = $Executable; Sha256 = (Get-FileHash (Join-Path $source $Executable)).Hash }
        [IO.File]::WriteAllText($manifest, (ConvertTo-Json -InputObject @($entry)), [Text.UTF8Encoding]::new($true))
        & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script -TargetPath $target -SourceDirectory $source -ManifestPath $manifest -LogPath $log
    }
    if ($LASTEXITCODE -ne 0 -or (Test-Path $transaction) -or
        (Get-FileHash $target).Hash -ne (Get-FileHash (Join-Path $source $Executable)).Hash) { throw 'Подтверждение запуска не выполнено.' }
    $pidFile = Join-Path $root 'pid'
    if (!(Test-Path $pidFile)) { throw 'Тестовое приложение не запущено.' }
    $child = Get-Process -Id ([int](Get-Content $pidFile)) -ErrorAction SilentlyContinue
    Write-Host 'Подтверждение запуска проверено.'
} finally {
    if ($child -and $child.Path -eq $target) { $child.Kill(); $child.WaitForExit(10000) | Out-Null }
    if ([IO.Path]::GetFileName($root) -match '^pulse-ack-test-[a-f0-9]{32}$' -and
        [IO.Path]::GetDirectoryName($root) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        [IO.Directory]::Delete($root, $true)
    }
}
