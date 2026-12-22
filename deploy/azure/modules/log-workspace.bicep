// The Log Analytics workspace of the hosting (CLD-004): the Container Apps environment logs to it and, when the
// monitoring module is on (CLD-077), the Application Insights component is workspace-based on it. It is its own module
// so that the monitoring module can use the workspace before the container app (which receives the Application
// Insights connection string) is created.

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object
param workspaceName string = 'log-mcptasks'

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: workspaceName
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

output workspaceName string = workspace.name
output workspaceId string = workspace.id
