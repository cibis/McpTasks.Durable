// Databases of ONE test phase on an existing server (CLD-003). Deploy it at the start of the phase with
//   az deployment group create -g <group> -f modules/sql-databases.bicep -p serverName=<server> databaseNames='["fast"]'
// and delete the databases after the phase (eng/azure/Remove-RunDatabase.ps1).
// Budget rule: databases are billed per started hour, each separately. At most 6 per
// run, DTU tiers S0 to S2, no elastic pool, never one database per test class.

targetScope = 'resourceGroup'

param serverName string
param location string = resourceGroup().location
param tags object = resourceGroup().tags

@description('Database names of this phase. 1 to 6; each name is 1 to 40 characters of a-z, 0-9 and -.')
@minLength(1)
@maxLength(6)
param databaseNames array

@description('DTU sku. S0, S1 or S2 only (S3 in five databases alone costs 1.01 USD).')
@allowed([
  'S0'
  'S1'
  'S2'
])
param sku string = 'S1'

@description('Database collation. The schema declares Latin1_General_100_BIN2 on every identifying column (SQL-015), so the database collation does not decide comparisons; the Azure default is kept.')
param collation string = 'SQL_Latin1_General_CP1_CI_AS'

@description('Maximum size in bytes. 2 GB is enough for the tests and valid for Standard.')
param maxSizeBytes int = 2147483648

@description('Scale-to-zero profile (CLD-090): a General Purpose serverless database (GP_S_Gen5_1, 0.5 to 1 vCore) that pauses after 15 idle minutes and bills storage only while paused; then sku is ignored. false (the default) = the DTU database of sku, exactly as before.')
param serverless bool = false

resource server 'Microsoft.Sql/servers@2023-08-01-preview' existing = {
  name: serverName
}

resource databases 'Microsoft.Sql/servers/databases@2023-08-01-preview' = [for name in databaseNames: {
  parent: server
  name: name
  location: location
  tags: tags
  sku: serverless ? {
    name: 'GP_S_Gen5_1'
    tier: 'GeneralPurpose'
    family: 'Gen5'
    capacity: 1
  } : {
    name: sku
    tier: 'Standard'
  }
  properties: union({
    collation: collation
    maxSizeBytes: maxSizeBytes
    zoneRedundant: false
    requestedBackupStorageRedundancy: 'Local'
  }, serverless ? {
    autoPauseDelay: 15
    minCapacity: json('0.5')
  } : {})
}]

output databaseNames array = [for (name, i) in databaseNames: databases[i].name]
