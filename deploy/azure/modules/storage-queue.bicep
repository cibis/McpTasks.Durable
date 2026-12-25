// Busy-marker queue of the scale-to-zero profile (CLD-087): a Storage account with ONE queue, `busy`. The sample server
// sends a message to it every 30 s while it has running, waiting or queued tasks (REF-046 to REF-051); the Container
// Apps scale rule of modules/container-apps.bicep reads the message count, so one to three live messages keep ONE
// replica. Opt-in: main.bicep deploys it only with scaleToZero. It lives in the run's resource group, so deleting the
// group removes it.
//
// Decisions:
//  - No shared key (allowSharedKeyAccess false): the app and the scale rule sign in with the user-assigned identity only.
//    No account key or connection string exists anywhere.
//  - The queue is created HERE; the app never creates it (REF-046).
//  - Roles at the scope of the account for the identity of the app: "Storage Queue Data Message Sender" (the marker) and
//    "Storage Queue Data Reader" (the scale rule reads the message count). Whether Reader is enough for the scale rule or
//    "Storage Queue Data Contributor" is needed is verified in the Azure test (CLD-089, verify).
//    Writing the assignments needs Owner, User Access Administrator or Role Based Access Control Administrator.
//  - Cost: a few cents a month for the messages and the operations (not counted in the estimate, CLD-092).

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Storage account name: 3 to 24 lowercase letters and digits, globally unique. The scripts derive it from the run ID (Get-StorageAccountName).')
@minLength(3)
@maxLength(24)
param accountName string

@description('Queue name of the busy marker (the sample setting Sample__BusyMarker__QueueName).')
@minLength(3)
@maxLength(63)
param queueName string = 'busy'

@description('Object ID of the user-assigned managed identity of the app (modules/key-vault.bicep): it gets the two queue data roles.')
@minLength(1)
param principalId string

// Built-in role IDs: public values, not tenant values.
var queueSenderRoleId = 'c6a89b2d-59bc-44d0-9896-0f6e12d7b80a'   // Storage Queue Data Message Sender
var queueReaderRoleId = '19e7f393-937e-4f77-808e-94535e297925'   // Storage Queue Data Reader

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: accountName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: {
    name: 'Standard_LRS'
  }
  properties: {
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource queueService 'Microsoft.Storage/storageAccounts/queueServices@2023-05-01' = {
  parent: account
  name: 'default'
}

resource busyQueue 'Microsoft.Storage/storageAccounts/queueServices/queues@2023-05-01' = {
  parent: queueService
  name: queueName
}

resource sender 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: account
  name: guid(account.id, principalId, queueSenderRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', queueSenderRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

resource reader 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: account
  name: guid(account.id, principalId, queueReaderRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', queueReaderRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

output accountName string = account.name
output queueName string = busyQueue.name
