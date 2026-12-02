targetScope = 'subscription'

// Scaffold only. No application code is deployed by this template.
// Before ANY approved deployment, an operator must check subscription/tenant,
// exact resource ownership and existing authentication without changing resources.
// Refuse an unsafe/unknown existing app; do not overwrite auth on active inference.
// Before publishing code, independently read back the COMPLETE Easy Auth policy,
// identity attachments, TLS and both basic-publishing policies. Fail closed.
// A successful ARM deployment is NOT evidence that these runtime gates passed.
// The deployment script, Entra registration and live checks are separate handoff
// requirements; this template must not be used to bypass them.

@description('Exact existing resource group from context.json; its tags and unrelated resources are not managed.')
@minLength(1)
param resourceGroupName string

@description('Approved hosting region from prepare-plan.json.deploymentVariables.location.')
@minLength(1)
param location string

@description('Exact environment name from prepare-plan.json.deploymentVariables.')
@minLength(1)
param environmentName string

@description('Scaffold session ID from prepare-plan.json.deploymentVariables.')
@minLength(1)
param sessionId string

@description('Approved deployer identifier from prepare-plan.json.deploymentVariables; used only as a resource tag.')
@minLength(1)
param deployedBy string

@description('Actual ISO 8601 scaffold creation timestamp, supplied by the deployment operator and preserved on reruns.')
@minLength(1)
param createdAt string

@description('Exact App Service Plan name from prepare-plan.json.naming.resources; no suffix is added.')
@minLength(1)
@maxLength(40)
param appServicePlanName string

@description('Exact App Service name from prepare-plan.json.naming.resources; no suffix is added.')
@minLength(2)
@maxLength(60)
param appServiceName string

@description('Approved single tenant from prepare-plan.json.security.tenantId.')
@minLength(36)
@maxLength(36)
param tenantId string

@description('Real API registration client ID. Required with no default; resolve only after deployment approval. Never deploy a validation-only GUID.')
@minLength(36)
@maxLength(36)
param apiApplicationClientId string

@description('Existing team-chat-users security-group object ID from prepare-plan.json.security.groupObjectId.')
@minLength(36)
@maxLength(36)
param groupObjectId string

@description('Approved Azure CLI public-client ID from prepare-plan.json.security.allowedClientIds[0].')
@minLength(36)
@maxLength(36)
param allowedCliClientId string

@description('Existing Astra caller UAMI name in the existing resource group, resolved read-only from its configured client ID.')
@minLength(1)
param astraIdentityName string

@description('Existing Mini caller UAMI name in the existing resource group, resolved read-only from its configured client ID.')
@minLength(1)
param miniIdentityName string

@description('Trusted Gateway.BaseUrl from src/GatewayChat.Api/appsettings.json; do not substitute a different gateway.')
@minLength(1)
param gatewayBaseUrl string

@description('Gateway.TokenScope from src/GatewayChat.Api/appsettings.json; existing inference authorization remains unchanged.')
@minLength(1)
param gatewayTokenScope string

@description('Exact two Gateway.AllowedModels from source appsettings, in source order.')
@minLength(2)
@maxLength(2)
param gatewayAllowedModels string[]

var tags = {
  'app-onboard-skill': 'true'
  'app-onboard-session-id': sessionId
  'created-at': createdAt
  environment: environmentName
  'deployed-by': deployedBy
}

// Existing means no resource-group PUT, tag update or resource-group creation.
resource existingResourceGroup 'Microsoft.Resources/resourceGroups@2026-06-01' existing = {
  name: resourceGroupName
}

module appService './modules/app-service.bicep' = {
  name: 'teamchat-app-service'
  scope: existingResourceGroup
  params: {
    location: location
    tags: tags
    appServicePlanName: appServicePlanName
    appServiceName: appServiceName
    tenantId: tenantId
    apiApplicationClientId: apiApplicationClientId
    groupObjectId: groupObjectId
    allowedCliClientId: allowedCliClientId
    astraIdentityName: astraIdentityName
    miniIdentityName: miniIdentityName
    gatewayBaseUrl: gatewayBaseUrl
    gatewayTokenScope: gatewayTokenScope
    gatewayAllowedModels: gatewayAllowedModels
  }
}

output appServiceId string = appService.outputs.appServiceId
output appServiceUrl string = appService.outputs.appServiceUrl
output authSettingsId string = appService.outputs.authSettingsId
