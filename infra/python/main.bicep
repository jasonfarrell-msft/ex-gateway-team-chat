targetScope = 'resourceGroup'

@description('Captured original .NET auth properties with ONLY the three approved inbound-auth switches changed.')
param dotnetAnonymousAuthProperties object

@description('Preserve the existing plan tags during the explicitly approved F1-to-S1 upgrade.')
param existingPlanTags object

var location = 'eastus2'
var pythonName = 'app-client-sandbox-teamchat-py-eus2-mx01'

resource plan 'Microsoft.Web/serverfarms@2026-08-01' = {
  name: 'asp-client-sandbox-teamchat-eus2-mx01'
  location: location
  tags: existingPlanTags
  kind: 'linux'
  sku: {
    name: 'S1'
    tier: 'Standard'
    capacity: 1
  }
  properties: {
    reserved: true
    perSiteScaling: false
    zoneRedundant: false
  }
}

resource astra 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: 'id-client-sandbox-astra-eus2-mx01'
}

resource mini 'Microsoft.ManagedIdentity/userAssignedIdentities@2024-11-30' existing = {
  name: 'id-client-sandbox-gpt54mini-eus2-mx01'
}

resource dotnet 'Microsoft.Web/sites@2026-08-01' existing = {
  name: 'app-client-sandbox-teamchat-eus2-mx01'
}

resource pythonApp 'Microsoft.Web/sites@2026-08-01' = {
  name: pythonName
  location: location
  kind: 'app,linux'
  tags: {
    environment: 'client-sandbox'
    application: 'teamchat-python'
    'source-repository': 'jasonfarrell-msft/ex-gateway-team-chat'
  }
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${astra.id}': {}
      '${mini.id}': {}
    }
  }
  properties: {
    serverFarmId: plan.id
    reserved: true
    httpsOnly: true
    publicNetworkAccess: 'Enabled'
    clientAffinityEnabled: false
    siteConfig: {
      linuxFxVersion: 'PYTHON|3.14'
      appCommandLine: 'python -m uvicorn gateway_chat_api:create_app --factory --host 0.0.0.0 --port 8000 --workers 1 --no-proxy-headers'
      alwaysOn: false
      numberOfWorkers: 1
      minTlsVersion: '1.2'
      scmMinTlsVersion: '1.2'
      ftpsState: 'Disabled'
      http20Enabled: true
      remoteDebuggingEnabled: false
      healthCheckPath: ''
      appSettings: [
        {
          name: 'SCM_DO_BUILD_DURING_DEPLOYMENT'
          value: 'true'
        }
        {
          name: 'ENABLE_ORYX_BUILD'
          value: 'true'
        }
        {
          name: 'LocalExecution__Enabled'
          value: 'false'
        }
        {
          name: 'PYTHONUNBUFFERED'
          value: '1'
        }
      ]
    }
  }
}

resource pythonAuth 'Microsoft.Web/sites/config@2026-08-01' = {
  parent: pythonApp
  name: 'authsettingsV2'
  properties: {
    platform: {
      enabled: false
    }
    globalValidation: {
      requireAuthentication: false
      unauthenticatedClientAction: 'AllowAnonymous'
      excludedPaths: []
    }
    httpSettings: {
      requireHttps: true
    }
    login: {
      tokenStore: {
        enabled: false
      }
    }
  }
}

// Keep provider registrations and attached identities; only inbound auth is disabled.
resource dotnetAuth 'Microsoft.Web/sites/config@2026-08-01' = {
  parent: dotnet
  name: 'authsettingsV2'
  properties: dotnetAnonymousAuthProperties
}

resource scmPublishing 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2026-08-01' = {
  parent: pythonApp
  name: 'scm'
  properties: {
    allow: false
  }
}

resource ftpPublishing 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2026-08-01' = {
  parent: pythonApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

output pythonUrl string = 'https://${pythonApp.properties.defaultHostName}'
