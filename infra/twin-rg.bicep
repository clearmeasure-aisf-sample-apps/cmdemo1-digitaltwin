// #74 (IaC only; not applied): the twin's own resource group, outside cmdemo1's.
// Apply with an identity that may write role assignments (Owner or User Access Administrator), once Jeffrey approves the
// move (docs/plans/74-twin-resource-group.md):
//   az deployment sub create -l southcentralus -f infra/twin-rg.bicep -p deployerPrincipalId=<sp object id> runtimePrincipalId=<sp object id>
// Then infra/main.bicep deploys into it unchanged: Key Vault, SQL server and storage names carry uniqueString(resource group),
// so the new group gets new global names and the old ones stay intact for the copy and the rollback.
targetScope = 'subscription'

@description('The twin\'s resource group.')
param resourceGroupName string = 'rg-cmdemo1-twin'

param location string = 'southcentralus'

@description('Short name of the observed system (tags).')
param systemSlug string = 'cmdemo1'

@description('Object id of the identity that deploys the twin (CI and Octopus). Gets Contributor on the twin\'s group only. Empty: no assignment.')
param deployerPrincipalId string = ''

@description('Object id of the twin\'s runtime identity (Twin__Azure client). Gets Reader on each observed group. Empty: no assignment.')
param runtimePrincipalId string = ''

@description('The observed groups the twin reads (Resource Graph, ARM): Reader only, never a write role.')
param observedResourceGroups array = [
  'rg-${systemSlug}-nonprod'
  'rg-${systemSlug}-prod'
]

var contributorRoleId = 'b24988ac-6180-42a0-ab88-20f7382dd24c'

resource twinGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: {
    platform: 'clear-measure'
    purpose: 'digital-twin'
    system: systemSlug
    issue: 'cmdemo1-digitaltwin#74'
  }
}

module deployerAccess 'twin-rg-access.bicep' = if (!empty(deployerPrincipalId)) {
  name: 'twin-deployer-access'
  scope: twinGroup
  params: {
    principalId: deployerPrincipalId
    roleDefinitionId: contributorRoleId
  }
}

module observedReader 'twin-observed-reader.bicep' = [for rg in observedResourceGroups: if (!empty(runtimePrincipalId)) {
  name: 'twin-reader-${rg}'
  scope: resourceGroup(rg)
  params: {
    principalId: runtimePrincipalId
  }
}]

output resourceGroupId string = twinGroup.id
