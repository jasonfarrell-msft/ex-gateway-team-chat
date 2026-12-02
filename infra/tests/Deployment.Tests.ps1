$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$tokens = $null
$errors = $null
$runner = Join-Path (Split-Path $PSScriptRoot -Parent) 'deploy.ps1'
$ast = [Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw ($errors -join "`n") }
foreach ($function in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($function.Extent.Text))
}

$settings = (Get-Content (Join-Path (Split-Path $PSScriptRoot -Parent) 'main.parameters.json') -Raw |
    ConvertFrom-Json -AsHashtable).parameters
$settings = @{
    tenantId = $settings.tenantId.value
    sessionId = $settings.sessionId.value
    groupObjectId = $settings.groupObjectId.value
    allowedCliClientId = $settings.allowedCliClientId.value
}
$management = 'https://management.azure.com'
$siteId = '/test-site'
$webApiVersion = '2026-08-01'
$clientId = '11111111-1111-4111-8111-111111111111'
$script:unownedHosting = $false

function New-AuthenticationFixture {
    @{
        platform = @{ enabled = $true }
        globalValidation = @{ requireAuthentication = $true; unauthenticatedClientAction = 'Return401'; excludedPaths = @() }
        httpSettings = @{ requireHttps = $true }
        identityProviders = @{
            azureActiveDirectory = @{
                enabled = $true
                registration = @{
                    clientId = $clientId
                    openIdIssuer = "https://login.microsoftonline.com/$($settings.tenantId)/v2.0"
                }
                validation = @{
                    allowedAudiences = @($clientId, "api://$clientId")
                    defaultAuthorizationPolicy = @{
                        allowedApplications = @($settings.allowedCliClientId)
                        allowedPrincipals = @{ groups = @($settings.groupObjectId) }
                    }
                }
            }
        }
        login = @{ tokenStore = @{ enabled = $false } }
    }
}

function Invoke-Rest {
    param([string] $Method, [string] $Url)
    if ($script:unownedHosting) {
        if ($Url -ne "$management${siteId}?api-version=$webApiVersion") {
            throw 'Test read past the ownership gate.'
        }
        return @{ id = '/replaced-site' }
    }
    if ($Method -ne 'get' -or $Url -notlike '*/config/authsettingsV2?api-version=*') {
        throw 'Test attempted an unexpected Azure operation.'
    }
    @{ properties = $script:fixture }
}

function Assert-Rejected {
    param([scriptblock] $Action, [string] $ExpectedMessage)
    $rejected = $false
    try { & $Action } catch {
        if ($_.Exception.Message -notlike "*$ExpectedMessage*") { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw "Expected rejection: $ExpectedMessage" }
}

$script:fixture = New-AuthenticationFixture
Assert-Authentication $clientId
$script:fixture.globalValidation.Remove('excludedPaths')
Assert-Authentication $clientId
$script:fixture.identityProviders.azureActiveDirectory.validation.defaultAuthorizationPolicy.allowedPrincipals.Remove('groups')
Assert-Rejected { Assert-Authentication $clientId } 'allowed groups'

$script:fixture = New-AuthenticationFixture
$script:fixture.identityProviders.azureActiveDirectory.validation.defaultAuthorizationPolicy.allowedPrincipals.identities = @($clientId)
Assert-Rejected { Assert-Authentication $clientId } 'Easy Auth'
$script:fixture = New-AuthenticationFixture
$script:fixture.globalValidation.excludedPaths = @('/conversations')
Assert-Rejected { Assert-Authentication $clientId } 'Easy Auth'
$script:fixture = New-AuthenticationFixture
$script:fixture.identityProviders.azureActiveDirectory.registration.openIdIssuer = 'https://login.microsoftonline.com/common/v2.0'
Assert-Rejected { Assert-Authentication $clientId } 'Easy Auth'
$script:fixture = New-AuthenticationFixture
$script:fixture.identityProviders.azureActiveDirectory.validation.allowedAudiences += 'https://management.azure.com'
Assert-Rejected { Assert-Authentication $clientId } 'API audiences'
$script:fixture = New-AuthenticationFixture
$script:fixture.identityProviders.google = @{ enabled = $true }
Assert-Rejected { Assert-Authentication $clientId } 'Unexpected enabled identity provider'
Assert-Rejected { Assert-OwnedResource @{ id = '/unowned' } } 'not owned'
$script:unownedHosting = $true
Assert-Rejected { Assert-Hosting } 'not owned'

$groupName = 'fixture-group'
$appName = 'fixture-app'
$planName = 'fixture-plan'
function Invoke-AzJson {
    param([string[]] $Arguments)
    if ($Arguments[0] -eq 'webapp') { return @{ id = '/appeared-site' } }
    if ($Arguments[0] -eq 'appservice') { return }
    throw 'Test attempted an unexpected CLI operation.'
}
Assert-Rejected { Assert-DeploymentTargets $clientId } 'not owned'
Write-Output 'Deployment guard tests passed, including fail-closed authentication, ownership readback and target rechecks before mutation. No Azure operations ran.'
