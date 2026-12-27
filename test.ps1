# This emulates a web browser (SPA) calling the Flights API Azure Function to getflight telemetry data.
# --- CONFIGURATION ---
$kvTenantId = "35497ce2-4b5c-46d5-8d83-8218ecdf3825"
$vaultName = "planewatch-kv"

if (-not (Get-AzContext)) {
    Connect-AzAccount -Tenant $kvTenantId | Out-Null
}

function Get-SecretValue ($SecretName) {
    return (Get-AzKeyVaultSecret -VaultName $vaultName -Name $SecretName -AsPlainText)
}

Write-Host "Fetching test configuration from Key Vault '$vaultName'..." -ForegroundColor Gray
$spaClientId   = Get-SecretValue "SpaClientId"
$apiClientId   = Get-SecretValue "FlightsApiClientId"
$functionUrl   = "https://flightsapifn.azurewebsites.net/api/Locations"
$scope         = "api://$apiClientId/Flights.ReadWrite"

# Construct full Entra ID v2.0 Consumer (MSA) endpoints
$authHost      = "https://login.microsoftonline.com"
$tenant        = "consumers"
$deviceCodeUrl = "$authHost/$tenant/oauth2/v2.0/devicecode"
$tokenUrl      = "$authHost/$tenant/oauth2/v2.0/token"

# 1. Request a Device Code from the 'consumers' (MSA) endpoint
$deviceCodeResponse = Invoke-RestMethod -Method Post `
    -Uri $deviceCodeUrl `
    -Body @{
        client_id = $spaClientId
        scope     = $scope
    }

# Display instructions to sign in via browser
Write-Host "`n$($deviceCodeResponse.message)`n" -ForegroundColor Yellow

# 2. Poll Entra ID until you finish signing in
$tokenResponse = $null
while (-not $tokenResponse) {
    Start-Sleep -Seconds $deviceCodeResponse.interval
    try {
        $tokenResponse = Invoke-RestMethod -Method Post `
            -Uri $tokenUrl `
            -Body @{
                grant_type  = "urn:ietf:params:oauth:grant-type:device_code"
                client_id   = $spaClientId
                device_code = $deviceCodeResponse.device_code
            }
    }
    catch {
        $err = $_.ErrorDetails.Message | ConvertFrom-Json
        if ($err.error -ne "authorization_pending") {
            throw $_
        }
    }
}

Write-Host "Authentication successful! Calling Azure Function..." -ForegroundColor Green
$headers = @{
    Authorization  = "Bearer $($tokenResponse.access_token)"
    "Content-Type" = "application/json"
}

# Raw JSON string
$json = @'
[
  {
    "LocationId": "166244",
    "IanaTimeZone": "America/Los_Angeles",
    "WindowsTimeZone": "Pacific Standard Time",
    "Owner": "",
    "Latitude": 47.62969,
    "Longitude": -122.09414
  }
]
'@

# 3. Test Endpoint (Should return 200 OK)
try {
    $postResponse = Invoke-RestMethod -Method Post -Uri $functionUrl -Headers $headers -Body $json
    Write-Host "POST /api/Locations succeeded:" -ForegroundColor Cyan
    $postResponse | ConvertTo-Json
}
catch {
    Write-Host "POST /api/Locations failed: $($_.Exception.Response.StatusCode) - $($_.ErrorDetails.Message)" -ForegroundColor Red
}
