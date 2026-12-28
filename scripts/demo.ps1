# Sends one payment per case and counts the charges that the processors really made.
$ErrorActionPreference = 'Stop'
$settings = Get-Content (Join-Path (Split-Path $PSScriptRoot) '.env') -Raw | ConvertFrom-StringData
$api = 'http://localhost:5100/payments'

function Send-Payment($token, $key) {
    $body = @{ amountMinor = 150000; currency = 'ARS'; cardToken = $token } | ConvertTo-Json
    Invoke-RestMethod $api -Method Post -Body $body -ContentType 'application/json' -Headers @{
        'X-Api-Key' = $settings.API_KEY; 'Idempotency-Key' = $key
    }
}

function Show-Payment($case, $payment) {
    $prefix = $payment.id -replace '-', ''
    $charges = @(Invoke-RestMethod "http://localhost:5101/charges?referencePrefix=$prefix" | ForEach-Object { $_ })
    [pscustomobject]@{
        Case     = $case
        Status   = $payment.status
        Attempts = ($payment.attempts | ForEach-Object { "$($_.processor):$($_.status)" }) -join ', '
        Charges  = $charges.Count
    }
}

$cases = [ordered]@{
    'Approved'                       = 'tok_approved'
    'Declined by the bank'           = 'tok_declined'
    'Alpha is down'                  = 'tok_alpha_down'
    'Alpha charges, answer is lost'  = 'tok_alpha_timeout_charged'
    'Alpha tries to charge too late' = 'tok_alpha_late'
    'Both are down'                  = 'tok_all_down'
}

$results = @(
    foreach ($case in $cases.Keys) {
        Show-Payment $case (Send-Payment $cases[$case] ([guid]::NewGuid().ToString()))
    }

    $key = [guid]::NewGuid().ToString()
    $null = Send-Payment 'tok_approved' $key
    Show-Payment 'Same request sent twice' (Send-Payment 'tok_approved' $key)

    $pending = Send-Payment 'tok_alpha_lost' ([guid]::NewGuid().ToString())
    Show-Payment 'Alpha stops answering' $pending
    $settled = Invoke-RestMethod "$api/$($pending.id)/reconcile" -Method Post -Headers @{ 'X-Api-Key' = $settings.API_KEY }
    Show-Payment '  the same one, reconciled' $settled
)
$results | Format-Table -AutoSize | Out-String -Width 120
