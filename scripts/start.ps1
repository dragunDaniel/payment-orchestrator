# Starts SQL Server, the simulated processors and the API. Ctrl+C stops the last two.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$envFile = Join-Path $root '.env'

function New-Secret {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# Each credential is created once and kept.
$saved = if (Test-Path $envFile) { Get-Content $envFile -Raw } else { '' }
foreach ($name in 'MSSQL_SA_PASSWORD', 'API_KEY', 'PANEL_JWT_KEY') {
    if ($saved -notmatch "(?m)^$name=") {
        # The prefix covers the character types that SQL Server requires in a password.
        $prefix = if ($name -eq 'MSSQL_SA_PASSWORD') { 'Aa1_' } else { '' }
        Add-Content $envFile "$name=$prefix$(New-Secret)" -Encoding ascii
    }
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
$env:PanelJwtKey = $settings.PANEL_JWT_KEY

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
    Remove-Item Env:ConnectionStrings__Payments, Env:ConnectionStrings__Processors, Env:ApiKey, Env:PanelJwtKey
}
