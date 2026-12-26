#Requires -Version 7.0
# Builds and runs the suites that start no containers. Used on Windows and macOS runners, which provide none.
$ErrorActionPreference = 'Stop'
$projects = @(
    'tests/StoveDotnet.UnitTests',
    'tests/StoveDotnet.Hosting.AcceptanceTests',
    'tests/StoveDotnet.Kafka.UnitTests',
    'tests/StoveDotnet.Oidc.AcceptanceTests')
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    # Every suite runs even when an earlier one fails, so one run reports all failures.
    $failed = @()
    foreach ($project in $projects) {
        Write-Host "==> $project"
        dotnet build $project -c Release
        if ($LASTEXITCODE -eq 0) { dotnet test --project $project -c Release --no-build }
        if ($LASTEXITCODE -ne 0) { $failed += $project }
    }
    if ($failed.Count -gt 0) { throw "Failed suites: $($failed -join ', ')" }
} finally { Pop-Location }
