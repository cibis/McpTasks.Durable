// Stage 2 hosting (CLD-004 to CLD-008): Log Analytics, Container Apps environment, the sample server
// and its `migrate` job. The sample server has NO authentication and trusts the header X-Sample-Owner,
// so the ingress is restricted to the IP ranges in allowedIpRanges and the deployment refuses an empty list.

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Sample server image, for example ghcr.io/<owner>/mcptasks-sample-server:<tag>.')
param image string

@description('Allowed client ranges (CIDR or single IPv4). Required: the sample has no authentication.')
@minLength(1)
param allowedIpRanges array

@description('Never 0, never below 2 (every replica claims work and tools run after the HTTP reply), except with scaleToZero, which sets 0 itself (CLD-085).')
@minValue(2)
param minReplicas int = 2

@description('Upper bound of replicas. 4 by default. The scale-to-zero profile passes 1: Azure cannot choose which replica a scale-in removes, so with more than one replica it could stop one that still runs a task (CLD-085). Without scaleToZero keep it at or above minReplicas.')
@minValue(1)
param maxReplicas int = 4

@description('Opt-in (CLD-084, default false): scale to zero replicas. minReplicas is then 0 whatever its value; the scale rules are an explicit HTTP rule (a client call wakes the app) and an Azure Storage queue rule on the busy marker (busyStorageAccountName, busyQueueName); the mssql queued-tasks rule is NEVER created (it queries the database every 30 s and would stop a serverless database from pausing), so enableQueueScaling is ignored. The serving container also gets the busy-marker and database-wait settings, and a startup probe of 300 s. Pass maxReplicas 1.')
param scaleToZero bool = false

@description('Storage account of the busy marker (modules/storage-queue.bicep). Required with scaleToZero.')
param busyStorageAccountName string = ''

@description('Queue of the busy marker (created by modules/storage-queue.bicep).')
param busyQueueName string = 'busy'

@description('Stop timeout. Must exceed the drain window; the sample uses it as host shutdown timeout.')
@minValue(60)
@maxValue(600)
param terminationGracePeriodSeconds int = 330

@secure()
@description('Connection string of the application. The schema owner may be used on an ephemeral test database.')
param appConnectionString string

@secure()
@description('Connection string of the schema owner, used only by the migrate job.')
param migrateConnectionString string

@description('Queue-depth scaling with the KEDA mssql scaler. Unverified (never tried against Azure), so off by default.')
param enableQueueScaling bool = false

@secure()
@description('Read-only connection string for the scaler. Required when enableQueueScaling is true.')
param scalerConnectionString string = ''

@description('Queued tasks per replica that trigger scale-out.')
param queueTargetPerReplica int = 5

@description('false creates only the environment and the migrate job, so the schema can be applied before the first replica starts.')
param deployApp bool = true

@description('Resource ID of the user-assigned managed identity shared by the app and the migrate job (modules/key-vault.bicep).')
@minLength(1)
param identityResourceId string

@description('Client ID of that identity (not a secret): the sample server uses it to reach Key Vault.')
@minLength(1)
param identityClientId string

@description('Key URI without a version (https://<vault>.vault.azure.net/keys/<name>): wraps the Data Protection key ring.')
@minLength(1)
param keyVaultKeyId string

@description('Login server of the run\'s Azure Container Registry (CLD-056). Empty for an external image (GHCR, public): then no registry is configured. With a value, the app and the job pull with the user-assigned identity (role AcrPull, modules/registry-pull.bicep), never with a password.')
param registryServer string = ''

@description('Fully qualified Service Bus namespace (modules/service-bus.bicep). Not empty = the sample server runs with the signal broker (CLD-069).')
param serviceBusNamespace string = ''

@description('Name of the existing Log Analytics workspace (modules/log-workspace.bicep).')
param workspaceName string = 'log-mcptasks'

@secure()
@description('Application Insights connection string (modules/monitoring.bicep, CLD-077). Empty = no export of metrics and traces. With a value the app gets it as a Container Apps secret and passes it to the sample server as APPLICATIONINSIGHTS_CONNECTION_STRING. It is wired from the output of the monitoring module, never written in a file.')
param appInsightsConnectionString string = ''

param environmentName string = 'cae-mcptasks'
param appName string = 'ca-sample'
param migrateJobName string = 'caj-migrate'

var queueQuery = 'SELECT COUNT(*) FROM mcptasks.active_tasks WHERE status = N\'queued\''

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: workspaceName
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: environmentName
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: workspace.properties.customerId
        sharedKey: workspace.listKeys().primarySharedKey
      }
    }
  }
}

// The key ring (task database) is always wrapped with the Key Vault key, by the app and by `migrate`
// (which creates the first key) alike (CLD-041).
// The broker (CLD-069) reaches Service Bus with the same user-assigned identity (data roles of
// modules/service-bus.bicep); the setting names are the contract with the sample server (reference module), which
// reads them for serving and for `migrate`.
var brokerEnv = empty(serviceBusNamespace) ? [] : [
  {
    name: 'ServiceBus__Namespace'
    value: serviceBusNamespace
  }
]
var azureIdentityEnv = (!empty(serviceBusNamespace) || scaleToZero) ? [
  {
    name: 'Sample__ManagedIdentityClientId'
    value: identityClientId
  }
] : []
var commonEnv = concat([
  {
    name: 'Tasks__Provider'
    value: 'sqlserver'
  }
  {
    name: 'Sample__DataProtection__KeyVaultKeyId'
    value: keyVaultKeyId
  }
  {
    name: 'Sample__DataProtection__ManagedIdentityClientId'
    value: identityClientId
  }
], brokerEnv, azureIdentityEnv)

// Metrics and traces to Application Insights (CLD-077, REF-041): the sample server exports only when the setting is
// present. Only the serving app, not the migrate job.
var monitoringEnv = empty(appInsightsConnectionString) ? [] : [
  {
    name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
    secretRef: 'appinsights-connection'
  }
]

// Scale to zero (CLD-086): the serving container only, not `migrate`. The marker queue is read by the scale rule and written
// by the app (REF-046 to REF-051); the app waits up to 120 s for a paused serverless database before it serves (REF-043).
var scaleToZeroEnv = scaleToZero ? [
  {
    name: 'Sample__BusyMarker__StorageAccount'
    value: busyStorageAccountName
  }
  {
    name: 'Sample__BusyMarker__QueueName'
    value: busyQueueName
  }
  {
    name: 'Sample__DatabaseWaitSeconds'
    value: '120'
  }
] : []

// Scale rules. The mssql rule of enableQueueScaling exists only without scaleToZero. With scaleToZero a custom rule exists,
// so the implied default HTTP rule is gone: the HTTP rule is explicit (a client call wakes the app). The queue rule is
// the type azureQueue with the identity of the app (no key, no connection string): queueLength 5, one marker message per
// 30 s with a lifetime of 90 s, so one to three live messages mean one replica.
var mssqlRules = (enableQueueScaling && !scaleToZero) ? [
  {
    name: 'queued-tasks'
    custom: {
      type: 'mssql'
      metadata: {
        query: queueQuery
        targetValue: string(queueTargetPerReplica)
      }
      auth: [
        {
          secretRef: 'scaler-connection'
          triggerParameter: 'connectionString'
        }
      ]
    }
  }
] : []
var scaleToZeroRules = scaleToZero ? [
  {
    name: 'http'
    http: {
      metadata: {
        concurrentRequests: '10'
      }
    }
  }
  {
    name: 'busy-marker'
    azureQueue: {
      accountName: busyStorageAccountName
      queueName: busyQueueName
      queueLength: 5
      identity: identityResourceId
    }
  }
] : []

var identity = {
  type: 'UserAssigned'
  userAssignedIdentities: {
    '${identityResourceId}': {}
  }
}

var registries = empty(registryServer) ? [] : [
  {
    server: registryServer
    identity: identityResourceId
  }
]

// API 2025-01-01: the scale rule `identity` (queue rule of the scale-to-zero profile) needs it; 2024-03-01 rejects it
// (ContainerAppInvalidSchema; checked with Azure's own validation). The environment and the job stay on 2024-03-01.
resource app 'Microsoft.App/containerApps@2025-01-01' = if (deployApp) {
  name: appName
  location: location
  tags: tags
  identity: identity
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Single'
      registries: registries
      secrets: concat([
        {
          name: 'tasks-connection'
          value: appConnectionString
        }
      ], (enableQueueScaling && !scaleToZero) ? [
        {
          name: 'scaler-connection'
          value: scalerConnectionString
        }
      ] : [], empty(appInsightsConnectionString) ? [] : [
        {
          name: 'appinsights-connection'
          value: appInsightsConnectionString
        }
      ])
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
        ipSecurityRestrictions: [for (range, i) in allowedIpRanges: {
          name: 'allow-${i}'
          ipAddressRange: range
          action: 'Allow'
        }]
      }
    }
    template: {
      terminationGracePeriodSeconds: terminationGracePeriodSeconds
      containers: [
        {
          name: 'sample-server'
          image: image
          resources: {
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: concat(commonEnv, [
            {
              name: 'ConnectionStrings__Tasks'
              secretRef: 'tasks-connection'
            }
            {
              name: 'Tasks__TerminationGracePeriodSeconds'
              value: string(terminationGracePeriodSeconds)
            }
            {
              // Tests only: the sample has no authentication. Protected by the IP restriction above.
              name: 'Sample__TrustOwnerHeader'
              value: 'true'
            }
            {
              name: 'Sample__ExposeMetrics'
              value: 'true'
            }
          ], monitoringEnv, scaleToZeroEnv)
          probes: [
            {
              type: 'Liveness'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
              periodSeconds: 10
              failureThreshold: 3
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health/ready'
                port: 8080
              }
              periodSeconds: 5
              failureThreshold: 3
            }
            {
              type: 'Startup'
              httpGet: {
                path: '/health/startup'
                port: 8080
              }
              periodSeconds: 5
              // Scale to zero: the database wait (up to 120 s) runs BEFORE the server listens, so 60 x 5 s = 300 s.
              failureThreshold: scaleToZero ? 60 : 30
            }
          ]
        }
      ]
      scale: {
        minReplicas: scaleToZero ? 0 : minReplicas
        maxReplicas: maxReplicas
        rules: concat(mssqlRules, scaleToZeroRules)
      }
    }
  }
}

resource migrate 'Microsoft.App/jobs@2024-03-01' = {
  name: migrateJobName
  location: location
  tags: tags
  identity: identity
  properties: {
    environmentId: environment.id
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 600
      replicaRetryLimit: 0
      registries: registries
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: [
        {
          name: 'migrate-connection'
          value: migrateConnectionString
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: image
          command: [
            '/app/mcp-server'
          ]
          args: [
            'migrate'
          ]
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: concat(commonEnv, [
            {
              name: 'ConnectionStrings__Tasks'
              secretRef: 'migrate-connection'
            }
          ])
        }
      ]
    }
  }
}

output appName string = deployApp ? appName : ''
output appBaseUrl string = deployApp ? 'https://${app.?properties.configuration.ingress.fqdn}' : ''
output migrateJobName string = migrate.name
