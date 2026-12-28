# Sends one payment per case and counts the charges that the processors really made.
$ErrorActionPreference = 'Stop'
$settings = Get-Content (Join-Path (Split-Path $PSScriptRoot) '.env') -Raw | ConvertFrom-StringData
$api = 'http://localhost:5100/payments'

function Send-Payment($token, $amount, $key = [guid]::NewGuid().ToString()) {
    $body = @{ amountMinor = $amount * 100; currency = 'ARS'; cardToken = $token } | ConvertTo-Json
    Invoke-RestMethod $api -Method Post -Body $body -ContentType 'application/json' -Headers @{
        'X-Api-Key' = $settings.API_KEY; 'Idempotency-Key' = $key
    }
}

function Show-Payment($case, $payment) {
    $prefix = $payment.id -replace '-', ''
    $charges = @(Invoke-RestMethod "http://localhost:5101/charges?referencePrefix=$prefix" | ForEach-Object { $_ })
    [pscustomobject]@{
        Case     = $case
        Amount   = $payment.amountMinor / 100
        Status   = $payment.status
        Attempts = ($payment.attempts | ForEach-Object { "$($_.processor):$($_.status)" }) -join ', '
        Charges  = $charges.Count
    }
}

$results = @(
    Show-Payment 'Approved' (Send-Payment 'tok_approved' 1000)
    Show-Payment 'Declined by the bank' (Send-Payment 'tok_declined' 2000)
    Show-Payment 'Alpha is down' (Send-Payment 'tok_alpha_down' 3000)
    Show-Payment 'Alpha charges, answer is lost' (Send-Payment 'tok_alpha_timeout_charged' 4000)
    Show-Payment 'Alpha tries to charge too late' (Send-Payment 'tok_alpha_late' 5000)
    Show-Payment 'Both are down' (Send-Payment 'tok_all_down' 6000)

    $key = [guid]::NewGuid().ToString()
    $null = Send-Payment 'tok_approved' 7000 $key
    Show-Payment 'Same request sent twice' (Send-Payment 'tok_approved' 7000 $key)

    $pending = Send-Payment 'tok_alpha_lost' 8000
    Show-Payment 'Alpha stops answering' $pending
    $settled = Invoke-RestMethod "$api/$($pending.id)/reconcile" -Method Post -Headers @{ 'X-Api-Key' = $settings.API_KEY }
    Show-Payment '  the same one, reconciled' $settled

    Show-Payment 'Its refund will lose the answer' (Send-Payment 'tok_refund_timeout' 9000)
)
$results | Format-Table -AutoSize | Out-String -Width 120
