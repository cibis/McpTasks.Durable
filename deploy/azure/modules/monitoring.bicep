// Monitoring of the deployed sample server (CLD-077 to CLD-080). Optional: main.bicep deploys it only when
// deployMonitoring and deployHosting are true. Off by default (the CI and the cheap developer environments never set
// it); the parity runner turns it on.
//
//  - A workspace-based Application Insights component on the existing Log Analytics workspace. The sample server sends
//    its metrics (meter McpTasks) and traces to it when it has the connection string (REF-041). The connection string
//    is a secure output wired to the container app by main.bicep; no value is written in a file.
//  - An action group whose e-mail receivers come from the parameter alertEmails (empty by default: the rules still
//    fire and show in the portal, nobody is mailed). No address is ever committed.
//  - Scheduled query alert rules (log alerts on the table AppMetrics of the workspace) for the suggested alerts of
//    docs/architecture/12-observability.md section 12.1 that the exported metrics can express. What cannot be
//    expressed is listed in SETUP.md section 25 and in docs/guides/monitoring.md. Every rule has a severity and a
//    description that says what to do; alertRulesEnabled turns them all off without removing them.
// Metric names and attribute names are those of src/McpTasks.Durable/Telemetry/Contracts/README.md. In AppMetrics the
// metric name is the column Name, the attributes are in the column Properties, a counter arrives as the Sum of each
// export interval, a gauge as its Max, and a histogram only as Sum, Min, Max and ItemCount (no percentiles).

targetScope = 'resourceGroup'

param location string = resourceGroup().location
param tags object

@description('Resource ID of the existing Log Analytics workspace (modules/log-workspace.bicep).')
param workspaceId string

param appInsightsName string = 'appi-mcptasks'
param actionGroupName string = 'ag-mcptasks'

@description('E-mail addresses of the action group. Empty by default; never put a real address in a file of the repository, pass it as a parameter value of your own.')
param alertEmails array = []

@description('false creates every rule disabled (they can be enabled in the portal or by deploying again with true).')
param alertRulesEnabled bool = true

@description('Admission wait limit in seconds (DurableTasksOptions.AdmissionMaxWait; the default is min(TTL / 2, 30 minutes)). The alert fires when mcptasks.queue.oldest_age is above it.')
@minValue(1)
param admissionMaxWaitSeconds int = 1800

@description('Heartbeat duration alert: seconds. Evaluated on the maximum of the window (a histogram has no percentile in Application Insights), so it is stricter than the p99 of the guide.')
param heartbeatDurationSeconds int = 1

@description('Heartbeat lateness alert: seconds (maximum of the window, see above).')
param heartbeatLatenessSeconds int = 2

@description('Cleanup debt alert for SQL Server (mcptasks.db.cleanup_debt, version store size): 2 GB as bytes (verify the unit against your data: the metric has no declared unit).')
param cleanupDebtThreshold int = 2147483648

@description('Oldest open transaction alert: seconds (5 minutes).')
param oldestTransactionSeconds int = 300

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  kind: 'web'
  tags: tags
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspaceId
    IngestionMode: 'LogAnalytics'
  }
}

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: actionGroupName
  location: 'global'
  tags: tags
  properties: {
    groupShortName: 'mcptasks'
    enabled: true
    emailReceivers: [for (address, i) in alertEmails: {
      name: 'email-${i + 1}'
      emailAddress: address
      useCommonAlertSchema: true
    }]
  }
}

var guide = 'docs/guides/monitoring.md, section "Suggested alerts"'

// id, name, severity (0 critical to 4 verbose), frequency, window, description, query (a row = the condition holds).
var rules = [
  {
    id: 'fence-watchdog'
    title: 'McpTasks: an instance fenced itself (watchdog)'
    severity: 1
    frequency: 'PT5M'
    window: 'PT15M'
    description: 'An instance lost the database for SelfFenceAfter and stopped itself (fence.events reason watchdog). What to do: check database reachability and CPU starvation of that instance. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.fence.events" | where tostring(Properties["reason"]) == "watchdog" | where Sum > 0'
  }
  {
    id: 'instance-dead'
    title: 'McpTasks: tasks ended as instance_dead'
    severity: 1
    frequency: 'PT15M'
    window: 'PT1H'
    description: 'An instance crashed or was killed and its running tasks were failed (tasks.terminal reason instance_dead). Fires on any such task, also when a drain restart happened at the same time (the metrics cannot be matched): compare with instance.restarts cause drain. What to do: check the platform events and memory limits. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.tasks.terminal" | where tostring(Properties["reason"]) == "instance_dead" | where Sum > 0'
  }
  {
    id: 'heartbeat-duration'
    title: 'McpTasks: heartbeat duration above ${heartbeatDurationSeconds} s'
    severity: 2
    frequency: 'PT5M'
    window: 'PT5M'
    description: 'The longest heartbeat of the last 5 minutes took more than ${heartbeatDurationSeconds} s (maximum, not p99): early warning of a slow database or network. What to do: check database latency and connection limits. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.heartbeat.duration" | summarize longest = max(Max) | where longest > ${heartbeatDurationSeconds}'
  }
  {
    id: 'heartbeat-lateness'
    title: 'McpTasks: heartbeat lateness above ${heartbeatLatenessSeconds} s'
    severity: 2
    frequency: 'PT5M'
    window: 'PT5M'
    description: 'The heartbeat thread woke more than ${heartbeatLatenessSeconds} s late (maximum, not p99): CPU starvation. What to do: give the instances more CPU or fewer concurrent tasks. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.heartbeat.lateness" | summarize maxLateness = max(Max) | where maxLateness > ${heartbeatLatenessSeconds}'
  }
  {
    id: 'calls-rejected'
    title: 'McpTasks: calls rejected for queue_wait or shed'
    severity: 2
    frequency: 'PT5M'
    window: 'PT10M'
    description: 'Calls were rejected with reason queue_wait or shed in the last 10 minutes: the fleet is under-sized. What to do: add instances or raise MaxConcurrentTasks, check the database. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.calls.rejected" | where tostring(Properties["reason"]) in ("queue_wait", "shed") | summarize rejected = sum(Sum) | where rejected > 0'
  }
  {
    id: 'queue-oldest-age'
    title: 'McpTasks: oldest queued task older than AdmissionMaxWait'
    severity: 2
    frequency: 'PT5M'
    window: 'PT15M'
    description: 'mcptasks.queue.oldest_age is above ${admissionMaxWaitSeconds} s: admission estimates are wrong. What to do: compare admission.estimated_wait with queue.wait and look for stuck instances. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.queue.oldest_age" | summarize oldest = max(Max) | where oldest > ${admissionMaxWaitSeconds}'
  }
  {
    id: 'db-cleanup-debt'
    title: 'McpTasks: SQL Server version store above the threshold'
    severity: 2
    frequency: 'PT5M'
    window: 'PT15M'
    description: 'mcptasks.db.cleanup_debt is above ${cleanupDebtThreshold} (2 GB of version store by default): cleanup is falling behind. What to do: find long transactions. See ${guide} and docs/guides/sqlserver.md.'
    query: 'AppMetrics | where Name == "mcptasks.db.cleanup_debt" | where tostring(Properties["provider"]) =~ "sqlserver" | summarize debt = max(Max) | where debt > ${cleanupDebtThreshold}'
  }
  {
    id: 'db-oldest-xact-age'
    title: 'McpTasks: a database transaction open longer than 5 minutes'
    severity: 2
    frequency: 'PT5M'
    window: 'PT10M'
    description: 'mcptasks.db.oldest_xact_age is above ${oldestTransactionSeconds} s: something holds back version cleanup. What to do: find and end the transaction. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.db.oldest_xact_age" | summarize oldest = max(Max) | where oldest > ${oldestTransactionSeconds}'
  }
  {
    id: 'cleaner-backlog'
    title: 'McpTasks: cleaner backlog growing for an hour'
    severity: 3
    frequency: 'PT15M'
    window: 'PT1H'
    description: 'mcptasks.cleaner.backlog rose in every quarter of an hour of the last hour and is above zero: finished rows are not deleted. What to do: check that a leader runs the cleaner and look at the database load. See ${guide}.'
    query: 'AppMetrics | where Name == "mcptasks.cleaner.backlog" | summarize level = max(Max) by bin(TimeGenerated, 15m) | order by TimeGenerated asc | serialize | extend delta = level - prev(level) | summarize bins = count(), rising = countif(delta > 0), lowest = min(level) | where bins >= 4 and rising >= bins - 1 and lowest > 0'
  }
]

resource alertRules 'Microsoft.Insights/scheduledQueryRules@2022-06-15' = [for rule in rules: {
  name: 'mcptasks-${rule.id}'
  location: location
  tags: tags
  properties: {
    displayName: rule.title
    description: rule.description
    severity: rule.severity
    enabled: alertRulesEnabled
    evaluationFrequency: rule.frequency
    windowSize: rule.window
    scopes: [
      workspaceId
    ]
    criteria: {
      allOf: [
        {
          query: rule.query
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: {
            numberOfEvaluationPeriods: 1
            minFailingPeriodsToAlert: 1
          }
        }
      ]
    }
    actions: {
      actionGroups: [
        actionGroup.id
      ]
    }
  }
}]

@secure()
output connectionString string = appInsights.properties.ConnectionString
output appInsightsName string = appInsights.name
output actionGroupName string = actionGroup.name
output ruleCount int = length(rules)
