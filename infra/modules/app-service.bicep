targetScope = 'resourceGroup'

@description('Approved East US 2 hosting region.')
param location string

@description('Five session tags, applied only to the new hosting resources.')
param tags object

@description('Exact approved Linux S1 plan name.')
param appServicePlanName string

@description('Exact approved application name.')
param appServiceName string

@description('Approved Entra tenant ID.')
param tenantId string

@description('Real single-tenant, secretless, v2 API registration client ID; no default or placeholder.')
@minLength(36)
@maxLength(36)
param apiApplicationClientId string

@description('Only admitted security-group object ID.')
param groupObjectId string

@description('Only approved calling application: Azure CLI public client.')
param allowedCliClientId string

@description('Existing Astra caller UAMI name; no identity or inference RBAC changes.')
param astraIdentityName string

@description('Existing Mini caller UAMI name; no identity or inference RBAC changes.')
param miniIdentityName string

@description('Gateway.BaseUrl from source application configuration.')
param gatewayBaseUrl string

@description('Gateway.TokenScope from source application configuration.')
param gatewayTokenScope string

@description('Both allowed model aliases from source configuration, unchanged.')
@minLength(2)
@maxLength(2)
param gatewayAllowedModels string[]

resource astraIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: astraIdentityName
}

resource miniIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: miniIdentityName
}

resource appServicePlan 'Microsoft.Web/serverfarms@2026-08-01' = {
  name: appServicePlanName
  location: location
  tags: tags
  kind: 'linux'
  sku: {
    name: 'S1'
    tier: 'Standard'
    capacity: 1
  }
  properties: {
    reserved: true
  }
}

resource appService 'Microsoft.Web/sites@2026-08-01' = {
  name: appServiceName
  location: location
  tags: tags
  kind: 'app,linux'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${astraIdentity.id}': {}
      '${miniIdentity.id}': {}
    }
  }
  properties: {
    serverFarmId: appServicePlan.id
    reserved: true
    httpsOnly: true
    publicNetworkAccess: 'Enabled'
    clientAffinityEnabled: false
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      appCommandLine: 'dotnet GatewayChat.Api.dll'
      alwaysOn: true
      numberOfWorkers: 1
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
      ftpsState: 'Disabled'
      http20Enabled: true
      remoteDebuggingEnabled: false
      // Use authenticated manual health checks; do not exempt /health.
      healthCheckPath: ''
      appSettings: [
        {
          name: 'SCM_DO_BUILD_DURING_DEPLOYMENT'
          value: 'false'
        }
        {
          name: 'ENABLE_ORYX_BUILD'
          value: 'false'
        }
        {
          name: 'ASPNETCORE_ENVIRONMENT'
          value: 'Production'
        }
        {
          name: 'Gateway__BaseUrl'
          value: gatewayBaseUrl
        }
        {
          name: 'Gateway__TokenScope'
          value: gatewayTokenScope
        }
        {
          name: 'Gateway__AllowedClientIds__0'
          value: astraIdentity.properties.clientId
        }
        {
          name: 'Gateway__AllowedClientIds__1'
          value: miniIdentity.properties.clientId
        }
        {
          name: 'Gateway__AllowedModels__0'
          value: gatewayAllowedModels[0]
        }
        {
          name: 'Gateway__AllowedModels__1'
          value: gatewayAllowedModels[1]
        }
      ]
    }
  }
}

// ARM creates the site before this child: the initial empty-site window must
// contain NO inference code. Never publish until independent readback succeeds.
// Redeployment requires an external fail-closed preflight; Bicep cannot inspect
// or safely classify unknown active application code/auth before applying PUTs.
resource authentication 'Microsoft.Web/sites/config@2026-08-01' = {
  parent: appService
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: true
      runtimeVersion: '~1'
      configFilePath: ''
    }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: 'Return401'
      excludedPaths: []
    }
    httpSettings: {
      requireHttps: true
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: apiApplicationClientId
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenantId}/v2.0'
        }
        validation: {
          allowedAudiences: [
            apiApplicationClientId
            'api://${apiApplicationClientId}'
          ]
          defaultAuthorizationPolicy: {
            allowedApplications: [
              allowedCliClientId
            ]
            allowedPrincipals: {
              groups: [
                groupObjectId
              ]
              // No identities list: identities would provide an OR bypass.
            }
          }
        }
      }
      apple: {
        enabled: false
      }
      azureStaticWebApps: {
        enabled: false
      }
      facebook: {
        enabled: false
      }
      gitHub: {
        enabled: false
      }
      google: {
        enabled: false
      }
      legacyMicrosoftAccount: {
        enabled: false
      }
      twitter: {
        enabled: false
      }
      customOpenIdConnectProviders: {}
    }
    login: {
      allowedExternalRedirectUrls: []
      tokenStore: {
        enabled: false
      }
    }
  }
}

// Keep basic publishing disabled continuously; later ZIP deployment must use
// the approved operator's Entra SCM authorization, not publishing credentials.
resource scmPublishing 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2026-08-01' = {
  parent: appService
  name: 'scm'
  properties: {
    allow: false
  }
}

resource ftpPublishing 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2026-08-01' = {
  parent: appService
  name: 'ftp'
  properties: {
    allow: false
  }
}

output appServiceId string = appService.id
output appServiceUrl string = 'https://${appService.properties.defaultHostName}'
output authSettingsId string = authentication.id
