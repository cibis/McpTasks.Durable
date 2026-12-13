// Service Bus namespace of a run (CLD-067): the entities of the signal broker (McpTasks.Durable.AzureServiceBus) for its
// Azure tests and, optionally, for the sample server. Opt-in: main.bicep deploys it only when deployServiceBus is true.
//
// Decisions (also in SETUP.md, section 23):
//  - Standard tier: sessions are needed (queue `signals`) and no Premium feature is used (SBR-008). Billed per hour
//    of the namespace; the operations of a test run stay inside the monthly included operations.
//  - Local (SAS) authentication is OFF: Microsoft Entra only. No key or connection string exists anywhere.
//  - The two queues are created HERE, exactly per SBR-008: the broker never creates entities (SBR-007). The tests'
//    namespace also gets the numbered pairs work-1/signals-1 ... work-16/signals-16 with the same settings (CLD-073).
//  - Roles "Azure Service Bus Data Sender" and "Azure Service Bus Data Receiver" (built-in Azure RBAC roles) for each
//    principal of `principals` (the test identity, the app identity), at the scope of the namespace; no Manage right.
//    Writing them needs Owner, User Access Administrator or Role Based Access Control Administrator.

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Namespace name: 6 to 50 characters, letters, digits and hyphens, starting with a letter and ending with a letter or digit, globally unique. The scripts derive it from the run ID (Get-ServiceBusName).')
@minLength(6)
@maxLength(50)
param namespaceName string

@description('Principals that get the data roles: objects { id: <object id>, type: <User | ServicePrincipal | Group> }.')
param principals array = []

@description('Numbered queue pairs work-<n>/signals-<n>, n = 1..numberedQueuePairs, besides work/signals (CLD-073): one pair per test deployment that runs in broker mode (MCPTASKS_SERVICEBUS_QUEUE_PAIRS). 0 for the sample server\'s namespace; main.bicep gives the tests\' namespace 16.')
@minValue(0)
@maxValue(16)
param numberedQueuePairs int = 0

// Built-in role IDs: public values, not tenant values.
var dataSenderRoleId = '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
var dataReceiverRoleId = '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0'

resource namespace 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: namespaceName
  location: location
  tags: tags
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
  }
}

// SBR-008: wake-ups, no sessions; a wake-up lives 10 minutes (SBR-002).
resource workQueue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: namespace
  name: 'work'
  properties: {
    requiresSession: false
    lockDuration: 'PT30S'
    defaultMessageTimeToLive: 'PT10M'
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: false
    requiresDuplicateDetection: false
    enablePartitioning: false
  }
}

// SBR-008: targeted signals, session id = instance id, plus the fixed session `leader` whose messages live 10 min;
// the queue TTL must stay at least PT10M (messages set their own shorter TTL, e.g. the lease, SBR-004).
resource signalQueue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: namespace
  name: 'signals'
  properties: {
    requiresSession: true
    lockDuration: 'PT30S'
    defaultMessageTimeToLive: 'PT15M'
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: false
    requiresDuplicateDetection: false
    enablePartitioning: false
  }
}

// CLD-073: the numbered pairs, each with exactly the settings of `work` and `signals` above (SBR-008). A test process
// gets a disjoint set of pair numbers, so that two test deployments never share a queue pair (or its `leader` session).
resource numberedWorkQueues 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = [for i in range(1, numberedQueuePairs): {
  parent: namespace
  name: 'work-${i}'
  properties: {
    requiresSession: false
    lockDuration: 'PT30S'
    defaultMessageTimeToLive: 'PT10M'
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: false
    requiresDuplicateDetection: false
    enablePartitioning: false
  }
}]

resource numberedSignalQueues 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = [for i in range(1, numberedQueuePairs): {
  parent: namespace
  name: 'signals-${i}'
  properties: {
    requiresSession: true
    lockDuration: 'PT30S'
    defaultMessageTimeToLive: 'PT15M'
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: false
    requiresDuplicateDetection: false
    enablePartitioning: false
  }
}]

resource sender 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for p in principals: {
  scope: namespace
  name: guid(namespace.id, p.id, dataSenderRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', dataSenderRoleId)
    principalId: p.id
    principalType: p.type
  }
}]

resource receiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for p in principals: {
  scope: namespace
  name: guid(namespace.id, p.id, dataReceiverRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', dataReceiverRoleId)
    principalId: p.id
    principalType: p.type
  }
}]

output namespaceName string = namespace.name
@description('Fully qualified namespace, <name>.servicebus.windows.net (MCPTASKS_SERVICEBUS_NAMESPACE). Not a secret.')
output fullyQualifiedNamespace string = split(replace(namespace.properties.serviceBusEndpoint, 'https://', ''), ':')[0]
