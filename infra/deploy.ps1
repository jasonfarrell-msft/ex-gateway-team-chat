[CmdletBinding()]
param(
    [switch] $Deploy
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$subscriptionId = 'bb4b2781-6739-4fa1-994e-4ad6ce55c59c'
$webApiVersion = '2026-08-01'
$repository = Split-Path $PSScriptRoot -Parent
$parametersPath = Join-Path $PSScriptRoot 'main.parameters.json'
$parameters = (Get-Content $parametersPath -Raw | ConvertFrom-Json -AsHashtable).parameters
$settings = @{}
foreach ($key in $parameters.Keys) {
    $settings[$key] = $parameters[$key].value
}
$groupName = $settings.resourceGroupName
$appName = $settings.appServiceName
$planName = $settings.appServicePlanName
$scope = "/subscriptions/$subscriptionId/resourceGroups/$groupName"
$siteId = "$scope/providers/Microsoft.Web/sites/$appName"
$planId = "$scope/providers/Microsoft.Web/serverfarms/$planName"
$management = 'https://management.azure.com'
$graph = 'https://graph.microsoft.com/v1.0'
$sessionTag = "gatewaychat-session:$($settings.sessionId)"
$auditPath = Join-Path $repository ".copilot-azure/sessions/$($settings.sessionId)/deploy-audit.log"

function Write-DeploymentAudit {
    param([string] $Command, [string] $Status)
    if ($Deploy) {
        $null = New-Item -ItemType Directory -Path (Split-Path $auditPath -Parent) -Force
        Add-Content -LiteralPath $auditPath -Value "$([DateTime]::UtcNow.ToString('o')) | $Command | $Status"
    }
}

function Invoke-AzJson {
    param([Parameter(Mandatory)][string[]] $Arguments)
    $command = "az $($Arguments[0..1] -join ' ')"
    if ($Arguments[0] -eq 'rest') {
        $methodIndex = [Array]::IndexOf($Arguments, '--method') + 1
        $command = "az rest $($Arguments[$methodIndex])"
    }
    Write-DeploymentAudit $command 'started'
    $status = 'failed'
    try {
        $output = & az @Arguments --subscription $subscriptionId --only-show-errors --output json
        if ($LASTEXITCODE -ne 0) {
            throw "Azure CLI failed ($command); no subsequent deployment step was run."
        }
        if ($output) {
            $result = $output -join "`n" | ConvertFrom-Json -AsHashtable -Depth 100
            $status = 'succeeded'
            return $result
        }
        $status = 'succeeded'
    } finally {
        Write-DeploymentAudit $command $status
    }
}

function Invoke-Rest {
    param([string] $Method, [string] $Url, [hashtable] $Body)
    $arguments = @('rest', '--method', $Method, '--url', $Url)
    if ($Body) {
        $arguments += @('--body', ($Body | ConvertTo-Json -Depth 30 -Compress))
    }
    Invoke-AzJson -Arguments $arguments
}

function Assert-EqualSet {
    param($Actual, $Expected, [string] $Description)
    $actualValues = @($Actual | Where-Object { $null -ne $_ } | Sort-Object -Unique)
    $expectedValues = @($Expected | Where-Object { $null -ne $_ } | Sort-Object -Unique)
    if ($actualValues.Count -ne $expectedValues.Count -or
        ($actualValues.Count -gt 0 -and @(Compare-Object $actualValues $expectedValues).Count -ne 0)) {
        throw "Unexpected $Description; refusing to publish."
    }
}

function Assert-OwnedResource {
    param([hashtable] $Resource)
    if (-not $Resource['tags'] -or $Resource.tags['app-onboard-session-id'] -ne $settings.sessionId -or
        $Resource.tags['app-onboard-skill'] -ne 'true') {
        throw "Existing resource $($Resource.id) is not owned by this scaffold; refusing to modify it."
    }
}

function Assert-Authentication {
    param([string] $ClientId)
    $auth = (Invoke-Rest get "$management$siteId/config/authsettingsV2?api-version=$webApiVersion").properties
    $aad = $auth.identityProviders.azureActiveDirectory
    $policy = $aad.validation.defaultAuthorizationPolicy
    if ($auth.platform.enabled -ne $true -or $auth.platform['configFilePath'] -or
        $auth.globalValidation.requireAuthentication -ne $true -or
        $auth.globalValidation.unauthenticatedClientAction -ne 'Return401' -or
        @($auth.globalValidation['excludedPaths'] | Where-Object { $null -ne $_ }).Count -ne 0 -or
        $auth.httpSettings.requireHttps -ne $true -or $aad.enabled -ne $true -or
        $aad.registration.clientId -ne $ClientId -or
        $aad.registration.openIdIssuer.TrimEnd('/') -ne "https://login.microsoftonline.com/$($settings.tenantId)/v2.0" -or
        $aad.registration['clientSecretSettingName'] -or $aad.registration['clientSecretCertificateThumbprint'] -or
        $auth.login.tokenStore.enabled -ne $false -or
        @($policy.allowedPrincipals['identities'] | Where-Object { $null -ne $_ }).Count -ne 0) {
        throw 'Easy Auth is missing or differs from the approved group-restricted bearer configuration.'
    }
    Assert-EqualSet $policy.allowedPrincipals['groups'] @($settings.groupObjectId) 'allowed groups'
    Assert-EqualSet $policy['allowedApplications'] @($settings.allowedCliClientId) 'calling applications'
    Assert-EqualSet $aad.validation['allowedAudiences'] @($ClientId, "api://$ClientId") 'API audiences'
    foreach ($provider in $auth.identityProviders.Keys) {
        if ($provider -eq 'customOpenIdConnectProviders') {
            if ($auth.identityProviders[$provider] -and $auth.identityProviders[$provider].Count -gt 0) {
                throw 'Unexpected custom identity provider.'
            }
        } elseif ($provider -ne 'azureActiveDirectory' -and $auth.identityProviders[$provider]['enabled']) {
            throw "Unexpected enabled identity provider: $provider."
        }
    }
}

function Assert-Hosting {
    $site = Invoke-Rest get "$management${siteId}?api-version=$webApiVersion"
    Assert-OwnedResource $site
    $config = (Invoke-Rest get "$management$siteId/config/web?api-version=$webApiVersion").properties
    $plan = Invoke-Rest get "$management${planId}?api-version=$webApiVersion"
    Assert-OwnedResource $plan
    if ($site.properties.httpsOnly -ne $true -or $site.properties.serverFarmId -ne $planId -or
        $site.identity.type -ne 'UserAssigned' -or $config.linuxFxVersion -ne 'DOTNETCORE|10.0' -or
        $config.minTlsVersion -ne '1.2' -or $config.scmMinTlsVersion -ne '1.2' -or
        $config.ftpsState -ne 'Disabled' -or $config.alwaysOn -ne $true -or
        $config.remoteDebuggingEnabled -eq $true -or $plan.sku.name -ne 'S1' -or
        $plan.sku.capacity -ne 1 -or $plan.properties.reserved -ne $true) {
        throw 'Hosting configuration differs from the approved Linux S1 plan.'
    }
    $identityIds = @(
        "$scope/providers/Microsoft.ManagedIdentity/userAssignedIdentities/$($settings.astraIdentityName)",
        "$scope/providers/Microsoft.ManagedIdentity/userAssignedIdentities/$($settings.miniIdentityName)"
    )
    Assert-EqualSet @($site.identity.userAssignedIdentities.Keys) $identityIds 'attached managed identities'
    foreach ($policyName in @('scm', 'ftp')) {
        $policy = Invoke-Rest get "$management$siteId/basicPublishingCredentialsPolicies/${policyName}?api-version=$webApiVersion"
        if ($policy.properties.allow -ne $false) {
            throw "$policyName basic publishing is not disabled."
        }
    }
    $appSettings = Invoke-AzJson @('webapp', 'config', 'appsettings', 'list', '--resource-group', $groupName,
        '--name', $appName, '--query', "[?starts_with(name, 'Gateway__') || name=='SCM_DO_BUILD_DURING_DEPLOYMENT']")
    $actual = @{}
    foreach ($setting in $appSettings) { $actual[$setting.name] = $setting.value }
    $source = (Get-Content (Join-Path $repository 'src/GatewayChat.Api/appsettings.json') -Raw | ConvertFrom-Json -AsHashtable).Gateway
    $expected = @{
        Gateway__BaseUrl = $settings.gatewayBaseUrl
        Gateway__TokenScope = $settings.gatewayTokenScope
        Gateway__AllowedClientIds__0 = $source.AllowedClientIds[0]
        Gateway__AllowedClientIds__1 = $source.AllowedClientIds[1]
        Gateway__AllowedModels__0 = $settings.gatewayAllowedModels[0]
        Gateway__AllowedModels__1 = $settings.gatewayAllowedModels[1]
        SCM_DO_BUILD_DURING_DEPLOYMENT = 'false'
    }
    Assert-EqualSet @($actual.Keys) @($expected.Keys) 'gateway configuration keys'
    foreach ($key in $expected.Keys) {
        if ($actual[$key] -ne $expected[$key]) { throw "Unexpected app setting: $key." }
    }
}

function Assert-DeploymentTargets {
    param([string] $ClientId)
    $currentSites = @(Invoke-AzJson @('webapp', 'list', '--resource-group', $groupName, '--query', "[?name=='$appName']"))
    $currentPlans = @(Invoke-AzJson @('appservice', 'plan', 'list', '--resource-group', $groupName, '--query', "[?name=='$planName']"))
    if ($currentSites.Count -gt 1 -or $currentPlans.Count -gt 1) { throw 'Ambiguous hosting resource lookup.' }
    foreach ($resource in @($currentSites) + @($currentPlans)) { Assert-OwnedResource $resource }
    if ($currentSites.Count -eq 1) {
        Assert-Authentication $ClientId
        Assert-Hosting
    }
}

$null = Invoke-AzJson @('bicep', 'build', '--file', (Join-Path $PSScriptRoot 'main.bicep'), '--stdout')
if (-not $Deploy) {
    Write-Output 'Bicep syntax checked only. No Azure objects changed. Deployment requires separate approval and -Deploy.'
    return
}

$account = Invoke-AzJson @('account', 'show')
if ($account.id -ne $subscriptionId -or $account.tenantId -ne $settings.tenantId) {
    throw 'Unexpected Azure subscription or tenant.'
}
$operator = Invoke-Rest get "$graph/me?`$select=id"
if ($operator.id -ne $settings.deployedBy) { throw 'Deployment operator differs from the approved parameters.' }
$group = Invoke-Rest get "$graph/groups/$($settings.groupObjectId)?`$select=id,displayName,securityEnabled"
if ($group.id -ne $settings.groupObjectId -or $group.displayName -ne 'team-chat-users' -or $group.securityEnabled -ne $true) {
    throw 'The required existing security group could not be verified.'
}

$sites = @(Invoke-AzJson @('webapp', 'list', '--resource-group', $groupName, '--query', "[?name=='$appName']"))
$plans = @(Invoke-AzJson @('appservice', 'plan', 'list', '--resource-group', $groupName, '--query', "[?name=='$planName']"))
if ($sites.Count -gt 1 -or $plans.Count -gt 1) { throw 'Ambiguous hosting resource lookup.' }
foreach ($resource in @($sites) + @($plans)) { Assert-OwnedResource $resource }

$filter = [Uri]::EscapeDataString("displayName eq '$appName'")
$selection = 'id,appId,tags,signInAudience,groupMembershipClaims,identifierUris,api,web,spa,publicClient,passwordCredentials,keyCredentials'
$applications = (Invoke-Rest get "$graph/applications?`$filter=$filter&`$select=$selection").value
if (@($applications).Count -gt 1) { throw 'Multiple API registrations have the approved name; refusing to guess.' }
if (@($applications).Count -eq 0) {
    if ($sites.Count -ne 0) { throw 'Existing app has no matching API registration; refusing unsafe redeployment.' }
    $scopeId = [guid]::NewGuid().ToString()
    $application = Invoke-Rest post "$graph/applications" @{
        displayName = $appName
        signInAudience = 'AzureADMyOrg'
        tags = @($sessionTag)
        groupMembershipClaims = 'SecurityGroup'
        api = @{
            requestedAccessTokenVersion = 2
            oauth2PermissionScopes = @(@{
                id = $scopeId
                value = 'user_impersonation'
                type = 'User'
                isEnabled = $true
                adminConsentDisplayName = 'Use the group-restricted sandbox conversation API'
                adminConsentDescription = 'Call the sandbox API as the signed-in user; team-chat-users membership is still required.'
                userConsentDisplayName = 'Use the sandbox conversation API'
                userConsentDescription = 'Call the sandbox API as you; membership in team-chat-users is required.'
            })
            preAuthorizedApplications = @(@{
                appId = $settings.allowedCliClientId
                delegatedPermissionIds = @($scopeId)
            })
        }
    }
} else {
    $application = $applications[0]
}

$apiId = $application.appId
$applicationId = $application.id
$application = Invoke-Rest get "$graph/applications/${applicationId}?`$select=$selection"
$scopes = @($application.api.oauth2PermissionScopes)
$preauthorized = @($application.api.preAuthorizedApplications)
if ($sessionTag -notin $application.tags -or $application.signInAudience -ne 'AzureADMyOrg' -or
    $application.groupMembershipClaims -ne 'SecurityGroup' -or $application.api.requestedAccessTokenVersion -ne 2 -or
    @($application.passwordCredentials).Count -ne 0 -or @($application.keyCredentials).Count -ne 0 -or
    @($application.web.redirectUris).Count -ne 0 -or @($application.spa.redirectUris).Count -ne 0 -or
    @($application.publicClient.redirectUris).Count -ne 0 -or
    $application.web.implicitGrantSettings.enableAccessTokenIssuance -eq $true -or
    $application.web.implicitGrantSettings.enableIdTokenIssuance -eq $true -or
    $scopes.Count -ne 1 -or $scopes[0].value -ne 'user_impersonation' -or $scopes[0].isEnabled -ne $true -or
    $preauthorized.Count -ne 1 -or $preauthorized[0].appId -ne $settings.allowedCliClientId) {
    throw 'API registration differs from the approved secretless single-tenant registration; it was not overwritten.'
}
Assert-EqualSet $preauthorized[0].delegatedPermissionIds @($scopes[0].id) 'preauthorized delegated permissions'
if (@($application.identifierUris).Count -eq 0 -and $sites.Count -eq 0) {
    $null = Invoke-Rest patch "$graph/applications/$applicationId" @{ identifierUris = @("api://$apiId") }
}
$application = Invoke-Rest get "$graph/applications/${applicationId}?`$select=id,appId,identifierUris"
Assert-EqualSet $application.identifierUris @("api://$apiId") 'API identifier URIs'

if ($sites.Count -eq 1) {
    Assert-Authentication $apiId
    Assert-Hosting
}
$filter = [Uri]::EscapeDataString("appId eq '$apiId'")
$principals = (Invoke-Rest get "$graph/servicePrincipals?`$filter=$filter&`$select=id,appId,accountEnabled").value
if (@($principals).Count -gt 1) { throw 'Ambiguous API service-principal lookup.' }
if (@($principals).Count -eq 0) {
    $principal = Invoke-Rest post "$graph/servicePrincipals" @{ appId = $apiId }
} else {
    $principal = $principals[0]
    if ($principal.accountEnabled -ne $true) { throw 'The existing API enterprise application is disabled.' }
}

$deploymentArguments = @('--location', $settings.location, '--name', 'teamchat-app-service',
    '--template-file', (Join-Path $PSScriptRoot 'main.bicep'), '--parameters', "@$parametersPath",
    "apiApplicationClientId=$apiId")
$preview = Invoke-AzJson (@('deployment', 'sub', 'what-if') + $deploymentArguments + @('--no-pretty-print'))
foreach ($change in $preview.changes) {
    if ($change.changeType -eq 'Delete') { throw "Unexpected deletion in what-if: $($change.resourceId)." }
    if ($change.changeType -notin @('NoChange', 'Ignore') -and
        $change.resourceId -ne $planId -and $change.resourceId -ne $siteId -and
        -not $change.resourceId.StartsWith("$siteId/", [StringComparison]::OrdinalIgnoreCase) -and
        $change.resourceId -ne "$scope/providers/Microsoft.Resources/deployments/teamchat-app-service") {
        throw "Unexpected resource change in what-if: $($change.resourceId)."
    }
}
Assert-DeploymentTargets $apiId
$deployment = Invoke-AzJson (@('deployment', 'sub', 'create') + $deploymentArguments)
Assert-Authentication $apiId
Assert-Hosting

$artifactRoot = Join-Path $repository ".copilot-azure/sessions/$($settings.sessionId)/artifacts"
$runDirectory = Join-Path $artifactRoot ([guid]::NewGuid().ToString())
$publishDirectory = Join-Path $runDirectory 'publish'
$zipPath = Join-Path $runDirectory 'app.zip'
$null = New-Item -ItemType Directory -Path $publishDirectory -Force
try {
    & dotnet publish (Join-Path $repository 'src/GatewayChat.Api/GatewayChat.Api.csproj') --configuration Release `
        --no-restore --self-contained false -p:UseAppHost=false --output $publishDirectory --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw 'API publish failed; inspect the error and restore dependencies if missing. Nothing was uploaded.' }
    [IO.Compression.ZipFile]::CreateFromDirectory($publishDirectory, $zipPath)
    Assert-Authentication $apiId
    Assert-Hosting
    $null = Invoke-AzJson @('webapp', 'deploy', '--resource-group', $groupName, '--name', $appName,
        '--src-path', $zipPath, '--type', 'zip', '--clean', 'true', '--restart', 'true',
        '--timeout', '600000', '--query', '{status:status,id:id}')
} finally {
    Remove-Item -LiteralPath $runDirectory -Recurse -Force
}

Assert-Authentication $apiId
Assert-Hosting
@{
    appUrl = $deployment.properties.outputs.appServiceUrl.value
    apiClientId = $apiId
    apiObjectId = $applicationId
    apiServicePrincipalId = $principal.id
    delegatedScope = "api://$apiId/user_impersonation"
    requiredGroup = $settings.groupObjectId
    runtimeVerification = 'Pending: authorized health, ten-response successes and gateway-denied cross-pairs must be observed separately.'
} | ConvertTo-Json
