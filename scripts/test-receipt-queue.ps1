#Requires -Version 7.0
# Run against a fresh mock stack only. This creates five demo accruals.
param([string]$ProjectName = 'ft-receipts')

$ErrorActionPreference = 'Stop'
$compose = @('compose', '-p', $ProjectName, '--profile', 'wiremock', '-f', "$PSScriptRoot/../docker-compose.yml",
    '-f', "$PSScriptRoot/../docker-compose.wiremock.yml")
$settings = docker @compose exec -T backend printenv ReceiptProvider__BaseUrl ReceiptProvider__DailyGlobalLimit ReceiptProvider__PerUserDailyLimit
if ($LASTEXITCODE -or ($settings -join ',') -ne 'http://wiremock:8080,3,2') {
    throw 'Expected WireMock and daily limits of 3 global / 2 per user. See README.md.'
}

function Get-LocalServiceUrl($Service, $Port) {
    $address = docker @compose port $Service $Port
    if ($LASTEXITCODE -or $address -notmatch ':(\d+)$') { throw "Missing port for $Service" }
    "http://127.0.0.1:$($Matches[1])"
}

$api = Get-LocalServiceUrl backend 8080
$frontend = Get-LocalServiceUrl frontend 80
$mock = Get-LocalServiceUrl wiremock 8080
$run = Get-Random -Minimum 10000000 -Maximum 99999990

function Get-ProviderCalls {
    $filter = @{ method = 'POST'; urlPath = '/api/v1/check/get' } | ConvertTo-Json
    (Invoke-RestMethod "$mock/__admin/requests/count" -Method Post -ContentType application/json -Body $filter).count
}

function Get-DemoHeaders($Email) {
    $body = @{ email = $Email; password = 'Password123!' } | ConvertTo-Json
    $auth = Invoke-RestMethod "$frontend/auth/v1/token?grant_type=password" -Method Post -ContentType application/json -Body $body
    @{ Authorization = "Bearer $($auth.access_token)" }
}

function Test-Scan($Headers, $Number, $ExpectedStatus, $ExpectedCalls, [switch]$CheckReplay) {
    # Prime the cache before writing. Both deferred and fetched purchases count immediately.
    $summaryUrl = "$api/api/v1/dashboard/summary?year=2026&month=12"
    $before = Invoke-RestMethod $summaryUrl -Headers $Headers
    $qr = "t=20261225T1815&s=349.93&fn=9900000000000001&i=$Number&fp=987654321&n=1"
    $body = @{ qrRaw = $qr } | ConvertTo-Json
    $scanHeaders = $Headers + @{ 'Idempotency-Key' = [guid]::NewGuid().ToString() }
    $scan = Invoke-RestMethod "$api/api/v1/accruals/scan-qr" -Headers $scanHeaders -Method Post -ContentType application/json -Body $body
    if ($CheckReplay) {
        $replay = Invoke-RestMethod "$api/api/v1/accruals/scan-qr" -Headers $scanHeaders -Method Post -ContentType application/json -Body $body
        if ($replay.accrualId -ne $scan.accrualId -or $replay.receiptId -ne $scan.receiptId) {
            throw 'Replaying a scan created another transaction or receipt.'
        }
    }
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(90)
    do {
        Start-Sleep -Seconds 2
        $status = Invoke-RestMethod "$api/api/v1/accruals/$($scan.accrualId)/receipt-status" -Headers $Headers
        if ($ExpectedStatus -eq 'Pending') {
            # Pending alone is ambiguous. Wait until the dispatcher has deferred this receipt.
            $sql = 'SELECT "NextFetchAt" > now() FROM receipts WHERE "Id" = ''{0}'';' -f [guid]$scan.receiptId
            $deferred = $sql | docker @compose exec -T postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At'
            if ($LASTEXITCODE) { throw 'Unable to check receipt schedule.' }
            if ($deferred -eq 't' -and $status.fetchAttempts -eq 0) { break }
        } elseif ($status.fetchStatus -eq 'Fetched') { break }
        if ($status.fetchStatus -ne 'Pending' -or [DateTimeOffset]::UtcNow -gt $deadline) {
            throw "Unexpected receipt state or timeout for FD $Number. Got $($status.fetchStatus), expected $ExpectedStatus."
        }
    } while ($true)
    $accrual = Invoke-RestMethod "$api/api/v1/accruals/$($scan.accrualId)" -Headers $Headers
    if ($accrual.type -cne 'Expense' -or $accrual.currency -ne 'RUB' -or $accrual.amount -ne 349.93) {
        throw "FD $Number should be a purchase of 349.93 RUB."
    }
    $after = Invoke-RestMethod $summaryUrl -Headers $Headers
    # Invoke-RestMethod parses JSON numbers as doubles. Compare the change in kopecks.
    $delta = [Math]::Round(($after.monthExpense - $before.monthExpense) * 100)
    if ($delta -ne 34993) {
        throw "FD $Number changed dashboard expenses by $delta kopecks, expected 34993."
    }
    $calls = Get-ProviderCalls
    if ($status.fetchStatus -ne $ExpectedStatus -or $calls -ne $ExpectedCalls) {
        throw "FD $Number returned $($status.fetchStatus) with $calls provider calls. Expected $ExpectedStatus and $ExpectedCalls."
    }
    Write-Output "FD $Number - $ExpectedStatus, provider calls $calls"
}

if ((Get-ProviderCalls) -ne 0) { throw 'Use a fresh stack with an empty request journal and fresh Redis quotas.' }
$first = Get-DemoHeaders user@example.com
$second = Get-DemoHeaders family@example.com
Test-Scan $first  ($run + 1) Fetched 1 -CheckReplay
Test-Scan $first  ($run + 2) Fetched 2
Test-Scan $first  ($run + 3) Pending 2
Test-Scan $second ($run + 4) Fetched 3
Test-Scan $second ($run + 5) Pending 3
