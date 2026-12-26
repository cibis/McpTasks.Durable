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
//  - ONE role at the scope of the account for the identity of the app: "Storage Queue Data Contributor". The app sends the
//    marker and CLEARS the queue when idle (the scaler reads only the approximate message count, so expired messages would
//    keep it above zero, REF-046, REF-050), and the scale rule reads the count. Measured in Azure: the scaler's reads work
//    with Reader and sends work with Message Sender; the data action that Clear Messages needs is not documented on the REST
//    page, and the account holds only the marker queue, so one broad role is used (clearing with Contributor is verified
//    in Azure: the replica scaled in, CLD-089).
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
var queueContributorRoleId = '974c5e8b-45b9-4653-ba55-5f855dd0fb88'   // Storage Queue Data Contributor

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

resource contributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: account
  name: guid(account.id, principalId, queueContributorRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', queueContributorRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

output accountName string = account.name
output queueName string = busyQueue.name
