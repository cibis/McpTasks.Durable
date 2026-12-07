// Per-run Azure Container Registry of the on-demand developer environment (CLD-056). It holds the sample
// server image that `az acr build` builds in Azure (Start-AzureEnv.ps1 -Profile hosting without -Image), so no
// GitHub, no local Docker push and no stored registry credential are needed. The CI runs never create it
// (main.bicep parameter deployRegistry is false by default).
//
// Decisions (also in SETUP.md, section 20):
//  - Basic SKU: the cheapest, enough for one image (list price about 0.167 USD per day).
//  - The admin user is DISABLED and anonymous pull is off (it does not exist on Basic): nothing can pull without an Azure identity
//    that holds AcrPull. The app and the migrate job pull with the user-assigned managed identity
//    (modules/registry-pull.bicep, container-apps.bicep `registries` with `identity`): no password, no secret.
//  - Public network access stays enabled (Basic has no private endpoint). The registry lives in the run's
//    resource group, so deleting the group deletes it and its images (nothing to purge, unlike the vault).

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Registry name: 5 to 50 lowercase letters and digits, globally unique. The scripts derive it from the run ID (Get-RegistryName).')
@minLength(5)
@maxLength(50)
param registryName string

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: registryName
  location: location
  tags: tags
  sku: {
    name: 'Basic'
  }
  properties: {
    adminUserEnabled: false
    // Anonymous pull is not an option of the Basic SKU (Standard and Premium only) and is off there: the property
    // is left out on purpose. Never raise the SKU and enable it.
    publicNetworkAccess: 'Enabled'
  }
}

output registryName string = registry.name
@description('Login server, for example <name>.azurecr.io: the prefix of the image reference.')
output loginServer string = registry.properties.loginServer
