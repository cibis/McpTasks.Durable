// Azure SQL logical server for one CI run (CLD-002). Creates no database: databases are deployed per
// phase by modules/sql-databases.bicep and deleted after it (never one per test class, CLD-003).

targetScope = 'resourceGroup'

param serverName string
param location string = resourceGroup().location
param tags object

@description('SQL administrator login. Not a secret; the password is.')
param adminLogin string = 'mcptasksadmin'

@secure()
param adminPassword string

@description('Public IPv4 address of the runner that deploys; it gets a firewall rule. Empty = no rule.')
param runnerIp string = ''

@description('Adds the rule 0.0.0.0 that lets every Azure service reach the server. Default false.')
param allowAzureServices bool = false

resource server 'Microsoft.Sql/servers@2023-08-01-preview' = {
  name: serverName
  location: location
  tags: tags
  properties: {
    administratorLogin: adminLogin
    administratorLoginPassword: adminPassword
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
    version: '12.0'
  }
}

// Proxy: every connection goes through the gateway, never redirected to the worker node, so a cut local
// forwarder or a KILL of sessions really ends a client's connection (the crash tests of the conformance suite).
resource connectionPolicy 'Microsoft.Sql/servers/connectionPolicies@2023-08-01-preview' = {
  parent: server
  name: 'default'
  properties: {
    connectionType: 'Proxy'
  }
}

resource runnerRule'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = if (!empty(runnerIp)) {
  parent: server
  name: 'runner-initial'
  properties: {
    startIpAddress: runnerIp
    endIpAddress: runnerIp
  }
}

resource azureServicesRule 'Microsoft.Sql/servers/firewallRules@2023-08-01-preview' = if (allowAzureServices) {
  parent: server
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

output serverName string = server.name
output serverFqdn string = server.properties.fullyQualifiedDomainName
