// Key ring protection (CLD-040 to CLD-044): the Key Vault, its one RSA key and the user-assigned managed
// identity that the container app and the migrate job share. The sample server wraps its Data Protection key
// ring (stored in the task database) with this key, through that identity: no secret exists anywhere.
//
// Decisions (each is also in SETUP.md, section 19):
//  - Standard SKU: software-protected keys, no HSM cost, no monthly key fee.
//  - Azure RBAC authorization, no access policies.
//  - Soft delete is on (mandatory). Purge protection is OFF on purpose: the vault is ephemeral (it lives for
//    one CI run) and teardown must purge it (eng/azure/Invoke-AzureDown.ps1) or the name and a soft-deleted
//    vault would stay for the retention period. PRODUCTION: turn purge protection on (it cannot be undone).
//  - Public network access stays enabled: the container app has no fixed outbound address. Only the app and
//    the job use it (identity plus RBAC). PRODUCTION: a private endpoint and publicNetworkAccess Disabled.
//  - No secret, certificate or other key is stored in it.
//  - One RSA 2048 key whose only operations are wrapKey and unwrapKey.
//  - The identity gets the built-in role "Key Vault Crypto Service Encryption User" (get, wrap, unwrap) at the
//    scope of the KEY, not the vault: per-key RBAC scope is supported for the Key Vault data plane.

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Vault name: 3 to 24 characters, globally unique. The scripts derive it from the run ID (Get-RunNames) so teardown can find a soft-deleted vault.')
@minLength(3)
@maxLength(24)
param vaultName string

@description('Name of the key that wraps the Data Protection key ring.')
@minLength(1)
@maxLength(127)
param keyName string = 'dataprotection'

param identityName string = 'id-mcptasks-app'

@description('Soft delete retention in days (7 is the minimum). Soft-deleted vaults are not billed.')
@minValue(7)
@maxValue(90)
param softDeleteRetentionInDays int = 7

// Built-in role "Key Vault Crypto Service Encryption User": keys/read (get), wrap, unwrap. A public built-in role
// ID, not a tenant value. Initialize-AzureCi.ps1 restricts the CI identity to assigning exactly this role.
var cryptoServiceEncryptionUserRoleId = 'e147488a-f6f5-4113-8e2d-b22465e65bf6'

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: identityName
  location: location
  tags: tags
}

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: vaultName
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: {
      family: 'A'
      name: 'standard'
    }
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: softDeleteRetentionInDays
    // enablePurgeProtection is left out on purpose (off): see the header. Never set it to false here, the
    // service rejects an explicit false.
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Allow'
      bypass: 'None'
    }
  }
}

resource key 'Microsoft.KeyVault/vaults/keys@2023-07-01' = {
  parent: vault
  name: keyName
  // Deliberately without a tag property, and nothing else that changes between deployments: a key cannot be
  // updated, so a second deployment of the same environment with any different value fails with
  // KeyCreationParametersDidNotMatchExistingKey (SETUP.md 20.8). Every property below is a constant.
  properties: {
    kty: 'RSA'
    keySize: 2048
    keyOps: [
      'wrapKey'
      'unwrapKey'
    ]
    attributes: {
      enabled: true
    }
  }
}

resource keyUse 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: key
  name: guid(key.id, identity.id, cryptoServiceEncryptionUserRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', cryptoServiceEncryptionUserRoleId)
    principalId: identity.properties.principalId
    // Required by the condition of the CI identity (it may only assign this role to service principals) and
    // avoids the replication delay of a fresh principal.
    principalType: 'ServicePrincipal'
  }
}

output vaultName string = vault.name
@description('Key URI without a version: the sample server setting Sample__DataProtection__KeyVaultKeyId.')
output keyUri string = '${vault.properties.vaultUri}keys/${key.name}'
output identityResourceId string = identity.id
@description('Object (principal) ID of the identity: the AcrPull role assignment of modules/registry-pull.bicep uses it. Not a secret.')
output identityPrincipalId string = identity.properties.principalId
@description('Client ID of the identity: the sample server setting Sample__DataProtection__ManagedIdentityClientId. Not a secret.')
output identityClientId string = identity.properties.clientId
