param (
    [switch]$Local,
    [string]$TableName = "Flights"
)

Import-Module Az.Storage
Import-Module AzTable

// Fill these in with your Key Vault tenant ID, resource group name, and storage account name
$kvTenantId = ""
$resourceGroupName  = ""
$storageAccountName = ""

if ($Local) {
    Write-Host "Targeting LOCAL Azurite Table Emulator..." -ForegroundColor Cyan
    # Uses Azurite's standard well-known local development connection string
    $ctx = New-AzStorageContext -Local
}
else {    
    Write-Host "Targeting CLOUD Azure Storage Account..." -ForegroundColor Yellow

    # Ensure we are connected to the right Entra ID tenant
    $azContext = Get-AzContext
    if (-not $azContext -or $azContext.Tenant.Id -ne $kvTenantId) {
        Connect-AzAccount -Tenant $kvTenantId | Out-Null
    }

    $storageAccount = Get-AzStorageAccount -ResourceGroupName $resourceGroupName -Name $storageAccountName
    $ctx = $storageAccount.Context
}

# Create the table if it doesn't already exist
$existingTable = Get-AzStorageTable -Name $TableName -Context $ctx -ErrorAction SilentlyContinue

if ($existingTable) {
    Write-Host "Table '$TableName' already exists." -ForegroundColor Gray
}
else {
    New-AzStorageTable -Name $TableName -Context $ctx | Out-Null
    Write-Host "Table '$TableName' created successfully!" -ForegroundColor Green
}
