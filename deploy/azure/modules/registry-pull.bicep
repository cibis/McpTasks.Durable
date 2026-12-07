// Lets the user-assigned managed identity of the app and the migrate job pull from the run's registry (CLD-056):
// the built-in role AcrPull (pull only, no push, no delete) at the scope of THE REGISTRY, the narrowest scope.
// Creating it needs Owner, User Access Administrator or Role Based Access Control Administrator, which the
// hosting profile already needs for the Key Vault role. Never used by the CI runs (they have no registry).

targetScope = 'resourceGroup'

param registryName string

@description('Object (principal) ID of the user-assigned identity (modules/key-vault.bicep output identityPrincipalId).')
@minLength(1)
param principalId string

// Built-in role "AcrPull": a public role ID, not a tenant value.
var acrPullRoleId = '7f951dda-4ed3-4680-a7ca-43fe172d538d'

resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' existing = {
  name: registryName
}

resource pull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: registry
  name: guid(registry.id, principalId, acrPullRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', acrPullRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}
