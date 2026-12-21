param([string[]]$Workflows = @('windows.yml', 'linux.yml'))
$ErrorActionPreference = 'Stop'
if (!$env:GITHUB_REPOSITORY -or !$env:GITHUB_SHA) { throw 'Не указан коммит CI.' }
$deadline = [DateTime]::UtcNow.AddMinutes(25)
foreach ($workflow in $Workflows) {
    $passed = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        $json = & gh api "repos/$env:GITHUB_REPOSITORY/actions/workflows/$workflow/runs?head_sha=$env:GITHUB_SHA&per_page=20"
        if ($LASTEXITCODE -ne 0) { throw "Не удалось прочитать CI $workflow." }
        $run = ($json | ConvertFrom-Json).workflow_runs | Where-Object { $_.event -eq 'push' -and $_.head_branch -eq 'main' } | Select-Object -First 1
        if ($run -and $run.status -eq 'completed') {
            if ($run.conclusion -ne 'success') { throw "CI $workflow завершился с результатом $($run.conclusion)." }
            $passed = $true
            break
        }
        Start-Sleep -Seconds 15
    }
    if (!$passed) { throw "Истекло время ожидания CI $workflow." }
}
