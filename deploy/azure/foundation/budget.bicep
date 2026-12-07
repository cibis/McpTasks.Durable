// One-time foundation (CLD-009): a subscription budget for resources tagged purpose=mcptasks-ci (the CI runs)
// and purpose=mcptasks-dev (the on-demand developer environments, CLD-045) by default.
//   az deployment sub create -l <location> -f budget.bicep -p @budget.parameters.json
// For developer environments only: deploy it with budgetName 'mcptasks-dev' and purposes ['mcptasks-dev']
// (SETUP.md section 9).
// It alerts; it does not stop anything. The hard stops are the run's cost guard and the sweeper.

targetScope = 'subscription'

@description('Budget name.')
param budgetName string = 'mcptasks-ci'

@description('Amount in the billing currency per month.')
@minValue(1)
param amount int = 20

@description('Start of the budget: first day of a month, yyyy-MM-dd. Must not be in the past by more than the current month.')
param startDate string

param endDate string = ''

@description('Alert recipients. At least one.')
@minLength(1)
param contactEmails array

@description('Values of the tag purpose that the budget counts: the CI runs and the developer environments.')
@minLength(1)
param purposes array = [
  'mcptasks-ci'
  'mcptasks-dev'
]

@description('Alert thresholds in percent of the amount.')
param thresholds array = [
  50
  80
  100
]

resource budget 'Microsoft.Consumption/budgets@2023-11-01' = {
  name: budgetName
  properties: {
    category: 'Cost'
    amount: amount
    timeGrain: 'Monthly'
    timePeriod: empty(endDate) ? {
      startDate: startDate
    } : {
      startDate: startDate
      endDate: endDate
    }
    filter: {
      tags: {
        name: 'purpose'
        operator: 'In'
        values: purposes
      }
    }
    notifications: toObject(thresholds, t => 'actual-${t}', t => {
      enabled: true
      operator: 'GreaterThanOrEqualTo'
      threshold: t
      thresholdType: 'Actual'
      contactEmails: contactEmails
    })
  }
}
