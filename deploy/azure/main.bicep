// One CI run (CLD-001): creates the run's resource group, the SQL server and, in stage 2, the Key Vault that
// wraps the Data Protection key ring (CLD-040) and the hosting. For a developer environment without an external
// image it also creates the run's container registry (CLD-056, deployRegistry). Opt-in, off by default (the CI
// tiers are unchanged): the Service Bus namespace of the signal broker (CLD-067, deployServiceBus), with data roles
// for the test identity and the app identity (CLD-068). Opt-in, off by default: monitoring (CLD-077, deployMonitoring):
// Application Insights on the hosting workspace, an action group and the alert rules. Opt-in, off by default: the
// scale-to-zero profile (CLD-084, scaleToZero): the app scales to 0 replicas, with the busy-marker Storage account.
// Everything lives in the group, so deleting the group removes everything (eng/azure/Invoke-AzureDown.ps1).
//   az deployment sub create -l <location> -f main.bicep -p @main.parameters.json
// Databases are NOT created here: each test phase deploys modules/sql-databases.bicep and deletes it after.

targetScope = 'subscription'

@description('Run ID: 1 to 24 characters of a-z, 0-9 and -, starting with a letter or digit (the scripts check the pattern).')
@minLength(1)
@maxLength(24)
param runId string

param location string

@description('Who or what started the run (tag). Not a secret.')
param owner string

@description('Who the environment is for: the CI runs (default) or an on-demand developer environment (CLD-045). Tag purpose.')
@allowed([
  'mcptasks-ci'
  'mcptasks-dev'
])
param purpose string = 'mcptasks-ci'

@description('Extra tags (the developer environment: env-name, created, env-profile, env-databases, env-sku). Never overrides the four standard tags.')
param extraTags object = {}

@description('Hours until the sweeper may delete the group (tag expires). The CI scripts allow 1 to 6, the developer scripts 1 to 168 (CLD-045).')
@minValue(1)
@maxValue(168)
param expiresHours int = 3

@description('Fallback base time of the expires tag, used only when expiresAt is empty (the CI default). utcNow() is allowed only as a parameter default and must feed nothing but the tags: the Key Vault key and other non-updatable resources never use it.')
param baseTime string = utcNow()

@description('Fixed value of the tag expires (yyyy-MM-ddTHH:mm:ssZ). The developer scripts compute it once per environment and pass the same value to every deployment of it, so that a repeated deployment writes identical tags. Empty = baseTime plus expiresHours.')
param expiresAt string = ''

param sqlAdminLogin string = 'mcptasksadmin'

@secure()
param sqlAdminPassword string

@description('Public IPv4 of the deploying runner (firewall rule). Other jobs add their own.')
param runnerIp string = ''

param allowAzureServices bool = false

@description('Stage 2: deploy the Container Apps hosting.')
param deployHosting bool = false

@description('Stage 2: sample server image (GHCR for the CI runs, or the run\'s own registry when deployRegistry is true).')
param image string = ''

@description('Developer environment (CLD-056): create the run\'s Azure Container Registry (Basic, admin user and anonymous pull off) together with the SQL server, so that the image can be built before the app. Keep it true in the later hosting deployments of the same run. The CI runs leave it false.')
param deployRegistry bool = false

@description('Registry name (5 to 50 lowercase letters and digits, globally unique); the scripts derive it from the run ID (Get-RegistryName). Required when deployRegistry is true.')
param registryName string = ''

@description('Stage 2: client ranges allowed to reach the sample server. Required when deployHosting is true.')
param allowedIpRanges array = []

@secure()
param appConnectionString string = ''

@secure()
param migrateConnectionString string = ''

param enableQueueScaling bool = false

@secure()
param scalerConnectionString string = ''

param terminationGracePeriodSeconds int = 330

@description('Stage 2: false deploys only the environment and the migrate job (run migrate, then deploy again with true).')
param deployApp bool = true

@description('Stage 2: Key Vault name (3 to 24 characters, globally unique). The scripts derive it from the run ID (Get-RunNames) so that teardown can find a soft-deleted vault. Required when deployHosting is true.')
param keyVaultName string = ''

@description('Stage 2: name of the RSA key that wraps the Data Protection key ring.')
param keyName string = 'dataprotection'

@description('Opt-in (CLD-067): a Standard Service Bus namespace with the queues work and signals of the signal broker, local auth off. Off by default. Pass the same value in every deployment of a run.')
param deployServiceBus bool = false

@description('Service Bus namespace name (6 to 50 characters, globally unique); the scripts derive it from the run ID (Get-ServiceBusName). Required when deployServiceBus is true.')
param serviceBusName string = ''

@description('Namespace of the deployed sample server (CLD-067): with the hosting and deployServiceBus, the server gets its OWN namespace, never the one of the tests (the Service Bus tests need exclusive use of the leader session). The scripts derive it from the run ID (Get-AppServiceBusName). Required when deployHosting and deployServiceBus are on.')
param appServiceBusName string = ''

@description('Object ID of the identity that runs the Service Bus tests (the developer\'s own sign-in): it gets the data roles (CLD-068). Empty = none. Not a secret.')
param dataPrincipalId string = ''

@description('Kind of dataPrincipalId, as Azure RBAC names it.')
@allowed([
  'User'
  'ServicePrincipal'
  'Group'
])
param dataPrincipalType string = 'User'

@description('Opt-in (CLD-077), needs deployHosting: a workspace-based Application Insights component on the hosting workspace, its connection string for the sample server, an action group and the alert rules of docs/guides/monitoring.md. Off by default: the CI and the cheap developer environments are unchanged. Pass the same value in every deployment of a run.')
param deployMonitoring bool = false

@description('E-mail addresses of the monitoring action group. Empty by default; the value is yours, never a file of the repository.')
param alertEmails array = []

@description('false deploys the alert rules disabled.')
param alertRulesEnabled bool = true

@description('Opt-in (CLD-084), needs deployHosting: the scale-to-zero profile. The app scales to 0 replicas (an HTTP call wakes it; a Storage queue rule on the busy marker keeps it while tasks run), never uses the mssql queue rule, and gets the busy-marker and database-wait settings. Creates the busy-marker Storage account. Pair it with a serverless database (modules/sql-databases.bicep, serverless) so that nothing keeps the database awake. Off by default. Pass the same value in every deployment of a run.')
param scaleToZero bool = false

@description('Storage account of the busy marker (3 to 24 lowercase letters and digits, globally unique); the scripts derive it from the run ID (Get-StorageAccountName). Required when scaleToZero is true.')
param busyStorageName string = ''

@description('Upper bound of replicas of the sample server. The scale-to-zero profile passes 1 (Azure cannot choose which replica to remove).')
@minValue(1)
param maxReplicas int = 4

var monitoringOn = deployHosting && deployMonitoring
var scaleToZeroOn = deployHosting && scaleToZero

var tags = union(extraTags, {
  purpose: purpose
  'run-id': runId
  expires: empty(expiresAt) ? dateTimeAdd(baseTime, 'PT${expiresHours}H', 'yyyy-MM-ddTHH:mm:ssZ') : expiresAt
  owner: owner
})

resource group 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: 'rg-mcptasks-${runId}'
  location: location
  tags: tags
}

module sqlServer 'modules/sql-server.bicep' = {
  scope: group
  name: 'sql-server'
  params: {
    serverName: 'sql-mcptasks-${runId}'
    location: location
    tags: tags
    adminLogin: sqlAdminLogin
    adminPassword: sqlAdminPassword
    runnerIp: runnerIp
    allowAzureServices: allowAzureServices
  }
}

// The registry is created with the server (first deployment), before the hosting, so `az acr build` can fill it.
module registry 'modules/container-registry.bicep' = if (deployRegistry) {
  scope: group
  name: 'container-registry'
  params: {
    location: location
    tags: tags
    registryName: registryName
  }
}

// The vault, its key and the identity exist before the first replica starts (CLD-040). The role assignment is
// inside the module, so the hosting module (which uses its outputs) starts after it.
module keyVault 'modules/key-vault.bicep' = if (deployHosting) {
  scope: group
  name: 'key-vault'
  params: {
    location: location
    tags: tags
    vaultName: keyVaultName
    keyName: keyName
  }
}

// AcrPull for the identity, before the app and the job are created with it (CLD-056).
module registryPull 'modules/registry-pull.bicep' = if (deployHosting && deployRegistry) {
  scope: group
  name: 'registry-pull'
  params: {
    registryName: registryName
    principalId: keyVault.?outputs.identityPrincipalId ?? ''
  }
  dependsOn: [
    registry
  ]
}

// The identities with data access (CLD-068): the test identity, and with the hosting the managed identity of the app
// and the migrate job: the test identity on the test namespace, the managed identity on the app namespace. The module
// loops over the list (known when it starts).
var testPrincipals = empty(dataPrincipalId) ? [] : [
  {
    id: dataPrincipalId
    type: dataPrincipalType
  }
]
var appPrincipals = deployHosting ? [
  {
    id: keyVault.?outputs.identityPrincipalId ?? ''
    type: 'ServicePrincipal'
  }
] : []

// The namespace of the tests (deployServiceBus).
module serviceBus 'modules/service-bus.bicep' = if (deployServiceBus) {
  scope: group
  name: 'service-bus'
  params: {
    location: location
    tags: tags
    namespaceName: serviceBusName
    principals: testPrincipals
    numberedQueuePairs: 16   // CLD-073: work-1/signals-1 ... work-16/signals-16; the sample server's namespace gets none
  }
}

// The namespace of the deployed sample server: its own, so that no test shares the leader session with a running
// server.
var appBroker = deployHosting && deployServiceBus

module appServiceBus 'modules/service-bus.bicep' = if (appBroker) {
  scope: group
  name: 'service-bus-app'
  params: {
    location: location
    tags: tags
    namespaceName: appServiceBusName
    principals: appPrincipals
  }
}

// The Log Analytics workspace of the hosting: its own module so that the monitoring module can use it before the app.
module hostingWorkspace 'modules/log-workspace.bicep' = if (deployHosting) {
  scope: group
  name: 'log-workspace'
  params: {
    location: location
    tags: tags
  }
}

// Application Insights, action group and alert rules (CLD-077): opt-in. The connection string is a secure output,
// wired below to the app; it is not an output of this template.
module monitoring 'modules/monitoring.bicep' = if (monitoringOn) {
  scope: group
  name: 'monitoring'
  params: {
    location: location
    tags: tags
    workspaceId: hostingWorkspace.?outputs.workspaceId ?? ''
    alertEmails: alertEmails
    alertRulesEnabled: alertRulesEnabled
  }
}

// Busy-marker queue of the scale-to-zero profile (CLD-087): Storage account, queue `busy` and the two queue data roles
// of the app identity. Opt-in.
module busyQueue 'modules/storage-queue.bicep' = if (scaleToZeroOn) {
  scope: group
  name: 'storage-queue'
  params: {
    location: location
    tags: tags
    accountName: busyStorageName
    principalId: keyVault.?outputs.identityPrincipalId ?? ''
  }
}

module hosting 'modules/container-apps.bicep' = if (deployHosting) {
  scope: group
  name: 'hosting'
  // The data roles of the identity exist before the app and the job start with the broker: the output used below
  // makes the hosting wait for the app namespace module (and, the same way, for the queue module with the roles of the
  // scale rule).
  dependsOn: [
    registryPull
  ]
  params: {
    scaleToZero: scaleToZeroOn
    busyStorageAccountName: busyQueue.?outputs.accountName ?? ''
    busyQueueName: busyQueue.?outputs.queueName ?? 'busy'
    maxReplicas: maxReplicas
    workspaceName: hostingWorkspace.?outputs.workspaceName ?? 'log-mcptasks'
    appInsightsConnectionString: monitoring.?outputs.connectionString ?? ''
    serviceBusNamespace: appServiceBus.?outputs.fullyQualifiedNamespace ?? ''
    registryServer: registry.?outputs.loginServer ?? ''
    location: location
    tags: tags
    identityResourceId: keyVault.?outputs.identityResourceId ?? ''
    identityClientId: keyVault.?outputs.identityClientId ?? ''
    keyVaultKeyId: keyVault.?outputs.keyUri ?? ''
    image: image
    allowedIpRanges: allowedIpRanges
    appConnectionString: appConnectionString
    migrateConnectionString: migrateConnectionString
    enableQueueScaling: enableQueueScaling
    scalerConnectionString: scalerConnectionString
    terminationGracePeriodSeconds: terminationGracePeriodSeconds
    deployApp: deployApp
  }
}

output resourceGroupName string = group.name
output sqlServerName string = sqlServer.outputs.serverName
output sqlServerFqdn string = sqlServer.outputs.serverFqdn
output sqlAdminLogin string = sqlAdminLogin
// The password is passed to the other jobs of the same run through the deployment record, not through
// GitHub: it is valid only while the run's server exists (deleted at the end), and the record is readable
// only to principals that can read deployments of the subscription. See SETUP.md, Security.
#disable-next-line outputs-should-not-contain-secrets
output sqlAdminPassword string = sqlAdminPassword
output appBaseUrl string = hosting.?outputs.appBaseUrl ?? ''
output appName string = hosting.?outputs.appName ?? ''
output migrateJobName string = hosting.?outputs.migrateJobName ?? ''
output registryName string = registry.?outputs.registryName ?? ''
output registryLoginServer string = registry.?outputs.loginServer ?? ''
output keyVaultName string = keyVault.?outputs.vaultName ?? ''
output keyVaultKeyUri string = keyVault.?outputs.keyUri ?? ''
output appIdentityClientId string = keyVault.?outputs.identityClientId ?? ''
output serviceBusNamespace string = serviceBus.?outputs.fullyQualifiedNamespace ?? ''
output appServiceBusNamespace string = appServiceBus.?outputs.fullyQualifiedNamespace ?? ''
output appInsightsName string = monitoring.?outputs.appInsightsName ?? ''
output monitoringRuleCount int = monitoring.?outputs.ruleCount ?? 0
