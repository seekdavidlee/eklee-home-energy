#!/usr/bin/env pwsh
# Copyright (c) 2026 Microsoft Corporation. All rights reserved.
# SPDX-License-Identifier: MIT
#Requires -Version 7.4

<#
.SYNOPSIS
    Configures Home Energy Entra application registrations or the Chromium CI identity.
.DESCRIPTION
    Creates or reuses the runtime SPA and API registrations and service principals, or configures
    dedicated E2E Entra apps and the runner-e2e GitHub environment. Does not
    deploy the service.
.PARAMETER E2eOnly
    Configures only runner-local E2E access.
.PARAMETER ConfigureApplication
    Creates or updates the Home Energy runtime SPA and API registrations and ensures their service principals exist.
.PARAMETER ApplicationOrigin
    HTTPS origin for the runtime SPA redirect URI, such as
    https://energy.example.com:8443/. Required when the SPA has no redirect
    URI. Omit it to keep existing redirect URIs unchanged.
.PARAMETER TenantId
    The Entra tenant. Sign in to Azure CLI as a user in this tenant first.
.PARAMETER GitHubRepository
    GitHub.com repository in owner/name format.
.EXAMPLE
    ./Deployment/Setup-Maintainer.ps1 -E2eOnly -TenantId $tenantId -WhatIf
.EXAMPLE
    ./Deployment/Setup-Maintainer.ps1 -ConfigureApplication -TenantId $tenantId -ApplicationOrigin https://energy.example.com:8443/ -WhatIf
.EXAMPLE
    ./Deployment/Setup-Maintainer.ps1 -ConfigureApplication -TenantId $tenantId
.NOTES
    Application setup requires Entra application permissions. E2E setup also
    requires app-role assignment permissions and GitHub repository administration access.
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$E2eOnly,
    [switch]$ConfigureApplication,
    [string]$ApplicationOrigin,
    [Parameter(Mandatory)]
    [guid]$TenantId,
    [ValidatePattern('^[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+$')]
    [string]$GitHubRepository = 'seekdavidlee/eklee-home-energy'
)

$ErrorActionPreference = 'Stop'

#region Functions
function Invoke-E2eCommand {
    param([string]$Program, [string[]]$Arguments)
    $output = & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Program $($Arguments[0]) failed (exit code $LASTEXITCODE)."
    }
    return $output
}

function Invoke-EntraJson {
    param([string[]]$Arguments)
    $output = Invoke-E2eCommand az ($Arguments + @('--only-show-errors', '--output', 'json'))
    return ($output -join "`n") | ConvertFrom-Json -AsHashtable
}

function Invoke-EntraWrite {
    param([string]$Method, [string]$Uri, [hashtable]$Body)
    $file = New-TemporaryFile
    try {
        $Body | ConvertTo-Json -Depth 10 -Compress | Set-Content -LiteralPath $file.FullName -Encoding utf8NoBOM
        $null = Invoke-E2eCommand az @('rest', '--method', $Method, '--url', $Uri, '--body', "@$($file.FullName)",
            '--headers', 'Content-Type=application/json', '--only-show-errors', '--output', 'none')
    } finally {
        Remove-Item -LiteralPath $file.FullName
    }
}

function Get-GitHubCollection {
    param([string]$Path, [string]$Collection)
    $output = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', '--paginate', '--slurp', "${Path}?per_page=100")
    foreach ($page in (($output -join "`n") | ConvertFrom-Json -AsHashtable)) {
        $page[$Collection]
    }
}

function Get-RunnerOidcSubject {
    param([string]$Repository)
    $output = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', "repos/$Repository/actions/oidc/customization/sub",
        '-H', 'X-GitHub-Api-Version: 2026-03-10')
    $settings = ($output -join "`n") | ConvertFrom-Json -AsHashtable
    if ($settings.use_default -ne $true) {
        throw 'The repository must use the default GitHub Actions OIDC subject template.'
    }

    $prefix = "repo:$Repository"
    if ($settings.sub_claim_prefix) {
        $owner, $name = $Repository.Split('/')
        $ownerPattern = [regex]::Escape($owner)
        $namePattern = [regex]::Escape($name)
        if ($settings.sub_claim_prefix -notmatch "\A(?:repo:)?(?:$ownerPattern/$namePattern|$ownerPattern@[0-9]+/$namePattern@[0-9]+)\z") {
            throw 'GitHub returned an unexpected OIDC subject prefix.'
        }
        $prefix = 'repo:' + ([string]$settings.sub_claim_prefix -creplace '^repo:', '')
    } elseif ($settings.use_immutable_subject -eq $true) {
        throw 'GitHub did not return the immutable OIDC subject prefix.'
    }
    return "${prefix}:environment:runner-e2e"
}

function Set-RunnerEnvironment {
    param([string]$Repository)
    $path = "repos/$Repository/environments/runner-e2e"
    $allowed = @('feature/*', 'fix/*', 'doc/*', 'refactor/*')
    $environment = Get-GitHubCollection "repos/$Repository/environments" environments |
        Where-Object name -EQ 'runner-e2e'

    if (-not $environment.deployment_branch_policy.custom_branch_policies) {
        if ($environment.protection_rules | Where-Object type -NE branch_policy) {
            throw 'Set runner-e2e to selected branches in GitHub first to preserve its existing protection rules.'
        }
        $null = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', '--method', 'PUT', $path, '--silent',
            '-F', 'deployment_branch_policy[protected_branches]=false', '-F', 'deployment_branch_policy[custom_branch_policies]=true')
    }

    $policies = @(Get-GitHubCollection "$path/deployment-branch-policies" branch_policies)
    if ($policies | Where-Object { $_.type -cne 'branch' -or $_.name -cnotin $allowed }) {
        throw "runner-e2e must allow only these branch patterns: $($allowed -join ', '). Remove unexpected policies in GitHub."
    }
    foreach ($branch in $allowed) {
        if ($branch -cnotin $policies.name) {
            $null = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', '--method', 'POST', "$path/deployment-branch-policies",
                '--silent', '-f', "name=$branch", '-f', 'type=branch')
        }
    }
}

function Get-EntraApp {
    param([string]$Name, [string[]]$LegacyNames)
    $apps = @(Invoke-EntraJson @('ad', 'app', 'list', '--all', '--display-name', $Name) |
        Where-Object displayName -EQ $Name)
    if ($apps.Count -gt 1) { throw "Multiple Entra app registrations are named '$Name'." }

    $legacyApps = @(foreach ($legacyName in $LegacyNames) {
        Invoke-EntraJson @('ad', 'app', 'list', '--all', '--display-name', $legacyName) |
            Where-Object displayName -EQ $legacyName
    })
    if ($legacyApps.Count -gt 1 -or ($apps.Count -and $legacyApps.Count)) {
        throw "Conflicting current or legacy Entra registrations for '$Name'."
    }
    if ($apps.Count -eq 0 -and $legacyApps.Count -eq 1) {
        $legacy = $legacyApps[0]
        Invoke-EntraWrite PATCH "https://graph.microsoft.com/v1.0/applications/$($legacy.id)" @{
            displayName = $Name
        }
        $legacy.displayName = $Name
        $apps = @($legacy)
    }

    $app = if ($apps.Count) { $apps[0] } else {
        Invoke-EntraJson @('ad', 'app', 'create', '--display-name', $Name, '--sign-in-audience', 'AzureADMyOrg')
    }
    if ($app.signInAudience -cne 'AzureADMyOrg' -or $app.passwordCredentials -or $app.keyCredentials -or
        $app.web.redirectUris -or $app.spa.redirectUris -or $app.publicClient.redirectUris -or $app.requiredResourceAccess) {
        throw "The app '$Name' is not a dedicated, credential-free, single-tenant E2E registration."
    }
    return $app
}

function ConvertTo-HomeEnergyApplicationOrigin {
    param([string]$Origin)
    $uri = $null
    if (-not [uri]::TryCreate($Origin, [UriKind]::Absolute, [ref]$uri) -or
        $uri.Scheme -cne 'https' -or $uri.UserInfo -or $uri.AbsolutePath -cne '/' -or $uri.Query -or $uri.Fragment) {
        throw 'ApplicationOrigin must be an HTTPS origin without a path, query, or fragment.'
    }
    return "$($uri.GetLeftPart([UriPartial]::Authority))/"
}

function Get-HomeEnergyApplication {
    param([string]$Name)
    $applications = @(Invoke-EntraJson @('ad', 'app', 'list', '--all', '--display-name', $Name) |
        Where-Object displayName -EQ $Name)
    if ($applications.Count -gt 1) { throw "Multiple Entra app registrations are named '$Name'." }
    if ($applications.Count) { return $applications[0] }
    return $null
}

function New-HomeEnergyApplication {
    param([string]$Name)
    return Invoke-EntraJson @('ad', 'app', 'create', '--display-name', $Name, '--sign-in-audience', 'AzureADMyOrg')
}

function Assert-HomeEnergyApplication {
    param([System.Collections.IDictionary]$Application, [ValidateSet('Api', 'Spa')][string]$Kind)
    if ($Application.signInAudience -cne 'AzureADMyOrg' -or
        $Application.passwordCredentials -or $Application.keyCredentials) {
        throw "The Home Energy $Kind registration must be single-tenant and have no client credentials."
    }
    if ($Kind -eq 'Api' -and (
        $Application.appRoles -or $Application.web.redirectUris -or $Application.spa.redirectUris -or
        $Application.publicClient.redirectUris -or $Application.requiredResourceAccess
    )) {
        throw 'The Home Energy API registration contains unexpected roles, redirect URIs, or API permissions.'
    }
    if ($Kind -eq 'Spa' -and (
        $Application.appRoles -or $Application.identifierUris -or $Application.api.oauth2PermissionScopes -or
        $Application.web.redirectUris -or $Application.publicClient.redirectUris
    )) {
        throw 'The Home Energy SPA registration contains unexpected API roles, scopes, identifiers, or redirect URIs.'
    }
}

function Initialize-HomeEnergyApplication {
    param([guid]$Tenant, [string]$Origin)
    if ($Origin) { $Origin = ConvertTo-HomeEnergyApplicationOrigin $Origin }
    $account = Invoke-EntraJson @('account', 'show')
    if ($account.user.type -ne 'user' -or $account.tenantId -ne "$Tenant") {
        throw "Sign in with az login as a user in the selected tenant ($Tenant)."
    }

    $apiName = 'home-energy-app-api'
    $spaName = 'home-energy-app-spa'
    $api = Get-HomeEnergyApplication $apiName
    $spa = Get-HomeEnergyApplication $spaName
    if ($api) { Assert-HomeEnergyApplication $api Api }
    if ($spa) { Assert-HomeEnergyApplication $spa Spa }
    $redirectUris = @($spa.spa.redirectUris | Where-Object { $_ })
    if (-not $Origin -and -not $redirectUris.Count) {
        throw 'Specify -ApplicationOrigin when the runtime SPA has no redirect URI configured.'
    }
    if (-not $api) { $api = New-HomeEnergyApplication $apiName }
    if (-not $spa) { $spa = New-HomeEnergyApplication $spaName }
    Assert-HomeEnergyApplication $api Api
    Assert-HomeEnergyApplication $spa Spa

    $graph = 'https://graph.microsoft.com/v1.0'
    $identifier = "api://$($api.appId)"
    $identifiers = @($api.identifierUris | Where-Object { $_ })
    if ($identifiers | Where-Object { $_ -cne $identifier }) {
        throw 'The Home Energy API registration has an unexpected identifier URI.'
    }

    $scopes = @($api.api.oauth2PermissionScopes | Where-Object { $_ })
    if ($scopes.Count -gt 1 -or ($scopes.Count -eq 1 -and
        ($scopes[0].value -cne 'access_as_user' -or $scopes[0].type -cne 'User' -or -not $scopes[0].isEnabled))) {
        throw 'The Home Energy API must expose only the enabled access_as_user delegated scope.'
    }
    $scope = if ($scopes.Count) { $scopes[0] } else {
        @{
            id = [guid]::NewGuid().ToString()
            value = 'access_as_user'
            type = 'User'
            isEnabled = $true
            adminConsentDisplayName = 'Access Home Energy'
            adminConsentDescription = 'Access Home Energy on behalf of the signed-in user.'
            userConsentDisplayName = 'Access Home Energy'
            userConsentDescription = 'Access your Home Energy account.'
        }
    }

    $apiUpdate = @{}
    if (-not $identifiers.Count) { $apiUpdate.identifierUris = @($identifier) }
    $apiSettings = if ($api.api -is [System.Collections.IDictionary]) { $api.api } else { @{} }
    if (-not $scopes.Count) { $apiSettings.oauth2PermissionScopes = @($scope) }
    if ($apiSettings.requestedAccessTokenVersion -ne 2) { $apiSettings.requestedAccessTokenVersion = 2 }
    if (-not $scopes.Count -or $api.api.requestedAccessTokenVersion -ne 2) { $apiUpdate.api = $apiSettings }

    $spaUpdate = @{}
    if ($Origin -and $Origin -cnotin $redirectUris) {
        $spaUpdate.spa = @{ redirectUris = $redirectUris + $Origin }
    }
    $requiredAccess = @($spa.requiredResourceAccess | Where-Object { $_ })
    $apiPermissions = @($requiredAccess | Where-Object { $_.resourceAppId -eq $api.appId })
    if ($apiPermissions.Count -gt 1) {
        throw 'The Home Energy SPA has duplicate permission entries for its API.'
    }
    $addApiPermission = $apiPermissions.Count -eq 0
    if ($apiPermissions.Count) {
        $access = @($apiPermissions[0].resourceAccess | Where-Object { $_ })
        if ($access | Where-Object { $_.id -ne $scope.id -or $_.type -cne 'Scope' }) {
            throw 'The Home Energy SPA has unexpected permissions for its API.'
        }
        if (-not $access.Count) {
            $apiPermissions[0].resourceAccess = @(@{ id = $scope.id; type = 'Scope' })
            $addApiPermission = $true
        }
    } else {
        $requiredAccess += @{ resourceAppId = $api.appId; resourceAccess = @(@{ id = $scope.id; type = 'Scope' }) }
    }

    if ($addApiPermission) { $spaUpdate.requiredResourceAccess = $requiredAccess }
    if ($apiUpdate.Count) { Invoke-EntraWrite PATCH "$graph/applications/$($api.id)" $apiUpdate }
    if ($spaUpdate.Count) { Invoke-EntraWrite PATCH "$graph/applications/$($spa.id)" $spaUpdate }

    $null = Get-EntraPrincipal $api.appId
    $null = Get-EntraPrincipal $spa.appId

    Write-Host "Home Energy API app registration: $($api.appId)"
    Write-Host "Home Energy SPA app registration: $($spa.appId)"
    Write-Host 'Service principals and application permissions are configured; grant tenant consent if required. No client secret was created.'
}

function Get-EntraPrincipal {
    param([guid]$ClientId)
    $principals = @(Invoke-EntraJson @('ad', 'sp', 'list', '--filter', "appId eq '$ClientId'"))
    if ($principals.Count -gt 1) { throw "Multiple Entra service principals match app '$ClientId'." }
    if ($principals.Count) { return $principals[0] }
    return Invoke-EntraJson @('ad', 'sp', 'create', '--id', "$ClientId")
}

function Initialize-RunnerIdentity {
    param([guid]$Tenant, [string]$Repository)
    $account = Invoke-EntraJson @('account', 'show')
    if ($account.user.type -ne 'user' -or $account.tenantId -ne "$Tenant") {
        throw "Sign in with az login as a user in the selected tenant ($Tenant)."
    }
    $repoOutput = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', "repos/$Repository")
    $canonicalRepository = (($repoOutput -join "`n") | ConvertFrom-Json -AsHashtable).full_name
    if ($canonicalRepository -ne $Repository) {
        throw 'GitHub returned a different repository. Specify its current owner/name explicitly.'
    }
    $Repository = $canonicalRepository
    $subject = Get-RunnerOidcSubject $Repository
    Set-RunnerEnvironment $Repository

    $graph = 'https://graph.microsoft.com/v1.0'
    $api = Get-EntraApp 'home-energy-ci-api' @('home-energy-api', "$Repository runner-e2e API")
    $client = Get-EntraApp 'home-energy-ci-workload' @('home-energy-workload', "$Repository runner-e2e workload")
    $identifier = "api://$($api.appId)"
    if ($client.appRoles -or $client.identifierUris -or $client.api.oauth2PermissionScopes -or
        $api.api.oauth2PermissionScopes -or ($api.identifierUris | Where-Object { $_ -cne $identifier })) {
        throw 'The existing registrations contain unexpected API scopes, roles, or identifier URIs.'
    }

    $role = @{
        id = '367f653c-e569-47a8-81f4-3d6b78d60fb7'
        value = 'HomeEnergy.Ci'
        displayName = 'Home Energy CI'
        description = 'Run isolated Home Energy Chromium tests.'
        allowedMemberTypes = @('Application')
        isEnabled = $true
    }
    $roles = @($api.appRoles | Where-Object { $_ })
    if ($roles.Count) {
        if ($roles.Count -ne 1 -or $roles[0].value -cne $role.value -or -not $roles[0].isEnabled -or
            @($roles[0].allowedMemberTypes).Count -ne 1 -or $roles[0].allowedMemberTypes[0] -cne 'Application') {
            throw "The test API must have only the $($role.value) application role."
        }
        $role = $roles[0]
    }

    $credential = @{
        name = 'github-runner-e2e'
        issuer = 'https://token.actions.githubusercontent.com'
        subject = $subject
        audiences = @('api://AzureADTokenExchange')
    }
    $apiCredentials = @(Invoke-EntraJson @('ad', 'app', 'federated-credential', 'list', '--id', $api.id))
    $clientCredentials = @(Invoke-EntraJson @('ad', 'app', 'federated-credential', 'list', '--id', $client.id))
    if ($apiCredentials.Count -or $clientCredentials.Count -gt 1) {
        throw 'The test registrations contain unexpected federated credentials.'
    }
    if ($clientCredentials.Count) {
        $existing = $clientCredentials[0]
        if ($existing.name -cne $credential.name -or $existing.issuer -cne $credential.issuer -or
            $existing.subject -cne $subject -or @($existing.audiences).Count -ne 1 -or
            $existing.audiences[0] -cne $credential.audiences[0]) {
            throw 'The workload already has a different federated credential. Review it manually before retrying.'
        }
    }

    $apiUpdate = @{}
    if (-not $roles.Count) { $apiUpdate.appRoles = @($role) }
    if (-not $api.identifierUris) { $apiUpdate.identifierUris = @($identifier) }
    if ($api.api.requestedAccessTokenVersion -ne 2) { $apiUpdate.api = @{ requestedAccessTokenVersion = 2 } }
    if ($apiUpdate.Count) { Invoke-EntraWrite PATCH "$graph/applications/$($api.id)" $apiUpdate }

    $apiPrincipal = Get-EntraPrincipal $api.appId
    $clientPrincipal = Get-EntraPrincipal $client.appId
    if ($clientPrincipal.passwordCredentials -or $clientPrincipal.keyCredentials) {
        throw 'The workload service principal already has credentials other than GitHub OIDC.'
    }
    $values = [ordered]@{
        E2E_TENANT_ID = "$Tenant"
        E2E_CLIENT_ID = $client.appId
        E2E_PRINCIPAL_OBJECT_ID = $clientPrincipal.id
        E2E_API_CLIENT_ID = $api.appId
    }
    $environmentPath = "repos/$Repository/environments/runner-e2e"
    $variables = @(Get-GitHubCollection "$environmentPath/variables" variables)
    foreach ($variable in $variables) {
        if ($values.Contains($variable.name) -and $values[$variable.name] -ne $variable.value) {
            throw "runner-e2e already has a different $($variable.name). Review existing variables before retrying."
        }
    }

    $assignments = @()
    $next = "$graph/servicePrincipals/$($clientPrincipal.id)/appRoleAssignments"
    while ($next) {
        if (-not $next.StartsWith("$graph/", [StringComparison]::Ordinal)) {
            throw 'Microsoft Graph returned an unexpected paging URL.'
        }
        $page = Invoke-EntraJson @('rest', '--method', 'GET', '--url', $next)
        $assignments += @($page.value | Where-Object { $_ })
        $next = $page.'@odata.nextLink'
    }
    if ($assignments | Where-Object { $_.resourceId -ne $apiPrincipal.id -or $_.appRoleId -ne $role.id }) {
        throw 'The workload service principal already has unexpected app-role assignments.'
    }
    if (-not $apiPrincipal.appRoleAssignmentRequired) {
        Invoke-EntraWrite PATCH "$graph/servicePrincipals/$($apiPrincipal.id)" @{ appRoleAssignmentRequired = $true }
    }
    if (-not $assignments.Count) {
        Invoke-EntraWrite POST "$graph/servicePrincipals/$($apiPrincipal.id)/appRoleAssignedTo" @{
            principalId = $clientPrincipal.id
            resourceId = $apiPrincipal.id
            appRoleId = $role.id
        }
    }
    if (-not $clientCredentials.Count) {
        Invoke-EntraWrite POST "$graph/applications/$($client.id)/federatedIdentityCredentials" $credential
    }
    foreach ($entry in $values.GetEnumerator()) {
        if ($entry.Key -notin $variables.name) {
            $null = Invoke-E2eCommand gh @('api', '--hostname', 'github.com', '--method', 'POST', "$environmentPath/variables",
                '--silent', '-f', "name=$($entry.Key)", '-f', "value=$($entry.Value)")
        }
    }
    Write-Host 'Home Energy runner-e2e is configured. No Azure resource permissions were granted.'
}
#endregion Functions

#region Main Execution
if ($MyInvocation.InvocationName -ne '.') {
    if ($E2eOnly -eq $ConfigureApplication) {
        throw 'Specify exactly one of -E2eOnly or -ConfigureApplication. This script does not deploy Home Energy.'
    }
    if ($TenantId -eq [guid]::Empty) { throw 'Specify a non-empty Entra tenant ID.' }
    if ($ConfigureApplication) {
        $operation = 'Configure Home Energy SPA and API registrations and service principals'
        if ($PSBoundParameters.ContainsKey('ApplicationOrigin')) {
            $ApplicationOrigin = ConvertTo-HomeEnergyApplicationOrigin $ApplicationOrigin
            $operation += " for $ApplicationOrigin"
        } else {
            $operation += ' without changing redirect URIs'
        }
        if ($PSCmdlet.ShouldProcess("Entra tenant $TenantId", $operation)) {
            Initialize-HomeEnergyApplication -Tenant $TenantId -Origin $ApplicationOrigin
        }
    } else {
        if ($ApplicationOrigin) { throw 'Use -ApplicationOrigin only with -ConfigureApplication.' }
        if ($PSCmdlet.ShouldProcess("$GitHubRepository and Entra tenant $TenantId",
                'Configure runner-e2e branch policies, dedicated app registrations, GitHub federation, the HomeEnergy.Ci role, and four environment variables')) {
            Initialize-RunnerIdentity -Tenant $TenantId -Repository $GitHubRepository
        }
    }
}
#endregion Main Execution
