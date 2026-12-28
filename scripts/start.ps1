# Starts SQL Server, the simulated processors and the API. Ctrl+C stops the last two.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$envFile = Join-Path $root '.env'

if (-not (Test-Path $envFile)) {
    # The prefix covers the character types that SQL Server requires in a password.
    @("MSSQL_SA_PASSWORD=Aa1_$([guid]::NewGuid().ToString('N'))", "API_KEY=$([guid]::NewGuid().ToString('N'))") |
        Set-Content $envFile -Encoding ascii
}
$settings = Get-Content $envFile -Raw | ConvertFrom-StringData

function Assert-Success($step) { if ($LASTEXITCODE -ne 0) { throw "$step failed." } }

docker compose --project-directory $root up --detach --wait
Assert-Success 'Starting SQL Server'
dotnet build $root --verbosity quiet
Assert-Success 'The build'

$server = "Server=127.0.0.1,14333;User Id=sa;Password=$($settings.MSSQL_SA_PASSWORD);TrustServerCertificate=True"
$env:ConnectionStrings__Payments = "$server;Database=Payments"
$env:ConnectionStrings__Processors = "$server;Database=Processors"
$env:ApiKey = $settings.API_KEY

$simulatorDir = Join-Path $root 'src/ProcessorSimulator/bin/Debug/net11.0'
$simulator = Start-Process dotnet 'ProcessorSimulator.dll --urls http://localhost:5101' `
    -WorkingDirectory $simulatorDir -NoNewWindow -PassThru
try {
    Push-Location (Join-Path $root 'src/PaymentOrchestrator.Api/bin/Debug/net11.0')
    Write-Host 'API: http://localhost:5100. To see every case, run scripts/demo.ps1 in another terminal.'
    dotnet PaymentOrchestrator.Api.dll --urls http://localhost:5100
}
finally {
    Pop-Location
    if (-not $simulator.HasExited) { $simulator.Kill() }
    Remove-Item Env:ConnectionStrings__Payments, Env:ConnectionStrings__Processors, Env:ApiKey
}
