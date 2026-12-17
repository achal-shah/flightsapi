$kvTenantId = "35497ce2-4b5c-46d5-8d83-8218ecdf3825"
$vaultName = "planewatch-kv"

if (-not (Get-AzContext)) {
    Connect-AzAccount -Tenant $kvTenantId | Out-Null
}

function Get-SecretValue ($SecretName) {
    return (Get-AzKeyVaultSecret -VaultName $vaultName -Name $SecretName -AsPlainText)
}

Write-Host "Fetching configuration from Key Vault '$vaultName'..." -ForegroundColor Gray

# --- CONFIGURATION ---
$tenantId        = Get-SecretValue "TenantId"
$iotClientId     = Get-SecretValue "AdsbDeviceClientId"
$iotClientSecret = Get-SecretValue "FlightsApiADSBClients"
$apiClientId     = Get-SecretValue "FlightsApiClientId"
$functionUrl     = "https://flightsapifn.azurewebsites.net/api/Flights"

# Safely build the https://microsoftonline.com token endpoint
$authDomain      = "login." + "microsoftonline.com"
$tokenUrl        = "https://$authDomain/$tenantId/oauth2/v2.0/token"

Write-Host "Requesting IoT Client Credentials token..." -ForegroundColor Gray

# 1. Acquire Token Silently (Client Credentials Flow)
# Note: Client Credentials ALWAYS uses the '/.default' scope
$tokenResponse = Invoke-RestMethod -Method Post `
    -Uri $tokenUrl `
    -Body @{
        client_id     = $iotClientId
        client_secret = $iotClientSecret
        scope         = "api://$apiClientId/.default"
        grant_type    = "client_credentials"
    }

if (-not $tokenResponse.access_token) {
    Write-Host "Failed to acquire token." -ForegroundColor Red
    exit 1
}

Write-Host "Token acquired! Testing Azure Function..." -ForegroundColor Green
$headers = @{
    Authorization  = "Bearer $($tokenResponse.access_token)"
    "Content-Type" = "application/json"
}

# 2. Positive Test: Call WRITE Endpoint (Expect 201 Created / 200 OK)
$payload = @{
    name    = "adsb-simulator"
} | ConvertTo-Json

try {
    $postResponse = Invoke-RestMethod -Method Post -Uri $functionUrl -Headers $headers -Body $payload
    Write-Host "POST /api/Flights succeeded:" -ForegroundColor Cyan
    $postResponse | ConvertTo-Json
}
catch {
    Write-Host "POST /api/Flights failed: $($_.Exception.Response.StatusCode) - $($_.ErrorDetails.Message)" -ForegroundColor Red
}