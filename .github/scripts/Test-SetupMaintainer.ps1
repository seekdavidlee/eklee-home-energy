#!/usr/bin/env pwsh
# Copyright (c) 2026 Microsoft Corporation. All rights reserved.
# SPDX-License-Identifier: MIT
#Requires -Version 7.4

<#
.SYNOPSIS
    Tests E2E setup with simulated Azure and GitHub CLI responses.
.DESCRIPTION
    Checks initial setup, idempotency, and rejection of conflicting access.
.EXAMPLE
    pwsh -NoProfile -File .github/scripts/Test-SetupMaintainer.ps1
.NOTES
    No cloud credentials or network access are required.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

#region Functions
function Assert-Setup {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function Invoke-E2eCommand {
    param([string]$Program, [string[]]$Arguments)
    $fixture = $script:fixture
    $route = if ($Program -eq 'gh') {
        $Arguments | Where-Object { $_ -like 'repos/*' }
    } else {
        $Arguments[0..1] -join ' '
    }
    $method = if ('--method' -in $Arguments) { $Arguments[[array]::IndexOf($Arguments, '--method') + 1] } else { 'GET' }

    if ($Program -eq 'gh') {
        Assert-Setup ('--hostname' -in $Arguments -and 'github.com' -in $Arguments) 'GitHub destination must be explicit.'
        switch ("$method $route") {
            "GET repos/$repository" { return @{ full_name = $repository } | ConvertTo-Json }
            "GET repos/$repository/actions/oidc/customization/sub" {
                return @{ use_default = $true; use_immutable_subject = $true; sub_claim_prefix = 'repo:example@123/energy@456' } |
                    ConvertTo-Json
            }
            "GET repos/$repository/environments?per_page=100" {
                return ConvertTo-Json -InputObject @(@{ environments = @($fixture.environment | Where-Object { $_ }) }) -Depth 10
            }
            "PUT $environmentPath" {
                Assert-Setup ('deployment_branch_policy[custom_branch_policies]=true' -in $Arguments) 'The environment must restrict branches.'
                $fixture.environment = @{ name = 'runner-e2e'; deployment_branch_policy = @{ custom_branch_policies = $true } }
            }
            "GET $environmentPath/deployment-branch-policies?per_page=100" {
                return ConvertTo-Json -InputObject @(@{ branch_policies = $fixture.policies }) -Depth 10
            }
            "POST $environmentPath/deployment-branch-policies" {
                $branch = ($Arguments | Where-Object { $_ -like 'name=*' }).Substring(5)
                Assert-Setup ('type=branch' -in $Arguments) 'Only branch policies can be created.'
                $fixture.policies += @{ name = $branch; type = 'branch' }
            }
            "GET $environmentPath/variables?per_page=100" {
                return ConvertTo-Json -InputObject @(@{ variables = $fixture.variables }) -Depth 10
            }
            "POST $environmentPath/variables" {
                $name = ($Arguments | Where-Object { $_ -like 'name=*' }).Substring(5)
                $value = ($Arguments | Where-Object { $_ -like 'value=*' }).Substring(6)
                $fixture.variables += @{ name = $name; value = $value }
            }
            default { throw "Unexpected GitHub request: $method $route" }
        }
        $fixture.writes++
        return
    }

    $api = $fixture.api
    $client = $fixture.client
    switch ($route) {
        'account show' { return @{ tenantId = $tenant; user = @{ type = 'user' } } | ConvertTo-Json -Depth 10 }
        'ad app' {
            if ($Arguments[2] -eq 'list' -or $Arguments[2] -eq 'create') {
                $name = $Arguments[[array]::IndexOf($Arguments, '--display-name') + 1]
                $app = if ($name -cin @('home-energy-ci-api', 'home-energy-api', "$repository runner-e2e API")) { $api }
                elseif ($name -cin @('home-energy-ci-workload', 'home-energy-workload', "$repository runner-e2e workload")) { $client }
                else { throw "Unexpected app registration: $name" }
                if ($Arguments[2] -eq 'create') {
                    $app.displayName = $name
                    $fixture.writes++
                    return $app | ConvertTo-Json -Depth 10
                }
                return ConvertTo-Json -InputObject @($app | Where-Object displayName -EQ $name) -Depth 10
            }
            if ($Arguments[2] -eq 'federated-credential' -and $Arguments[3] -eq 'list') {
                $entries = if ($client.id -in $Arguments) { $fixture.credentials }
                return ConvertTo-Json -InputObject @($entries | Where-Object { $_ }) -Depth 10
            }
        }
        'ad sp' {
            $app = if ($Arguments -like "*$($api.appId)*") { $api } else { $client }
            if ($Arguments[2] -eq 'create') {
                $app.principal.appId = $app.appId
                $fixture.writes++
                return $app.principal | ConvertTo-Json -Depth 10
            }
            return ConvertTo-Json -InputObject @($app.principal | Where-Object appId -EQ $app.appId) -Depth 10
        }
        default {
            $url = $Arguments[[array]::IndexOf($Arguments, '--url') + 1]
            $graph = 'https://graph.microsoft.com/v1.0'
            if ("$method $url" -ceq "GET $graph/servicePrincipals/$($client.principal.id)/appRoleAssignments") {
                return @{ value = $fixture.assignments } | ConvertTo-Json -Depth 10
            }
            $bodyArgument = $Arguments[[array]::IndexOf($Arguments, '--body') + 1]
            $body = Get-Content -LiteralPath $bodyArgument.Substring(1) -Raw | ConvertFrom-Json -AsHashtable
            switch ("$method $url") {
                "PATCH $graph/applications/$($api.id)" {
                    if ($body.Contains('displayName')) { $api.displayName = $body.displayName; break }
                    $api.appRoles = $body.appRoles
                    $api.identifierUris = $body.identifierUris
                    $api.api = $body.api
                }
                "PATCH $graph/applications/$($client.id)" { $client.displayName = $body.displayName }
                "PATCH $graph/servicePrincipals/$($api.principal.id)" {
                    $api.principal.appRoleAssignmentRequired = $body.appRoleAssignmentRequired
                }
                "POST $graph/servicePrincipals/$($api.principal.id)/appRoleAssignedTo" { $fixture.assignments += $body }
                "POST $graph/applications/$($client.id)/federatedIdentityCredentials" { $fixture.credentials += $body }
                default { throw "Unexpected Graph request: $method $url" }
            }
            $fixture.writes++
            return
        }
    }
    throw "Unexpected Azure CLI call: $($Arguments -join ' ')"
}
#endregion Functions

#region Main Execution
if ($MyInvocation.InvocationName -ne '.') {
    $tenant = '11111111-1111-1111-1111-111111111111'
    $repository = 'example/energy'
    $environmentPath = "repos/$repository/environments/runner-e2e"
    $setup = Join-Path $PSScriptRoot '..\..\Deployment\Setup-Maintainer.ps1'
    & $setup -E2eOnly -TenantId $tenant -WhatIf
    & $setup -ConfigureApplication -TenantId $tenant -ApplicationOrigin 'https://energy.example.com:8443' -WhatIf
    & $setup -ConfigureApplication -TenantId $tenant -WhatIf

    $mock = ${function:Invoke-E2eCommand}
    . $setup -TenantId $tenant
    ${function:Invoke-E2eCommand} = $mock
    $script:fixture = @{
        api = @{ id = 'api-object'; appId = '22222222-2222-2222-2222-222222222222'; signInAudience = 'AzureADMyOrg'; principal = @{ id = 'api-principal' } }
        client = @{ id = 'client-object'; appId = '33333333-3333-3333-3333-333333333333'; signInAudience = 'AzureADMyOrg'
            principal = @{ id = '44444444-4444-4444-4444-444444444444' } }
        environment = $null; policies = @(); variables = @(); assignments = @(); credentials = @(); writes = 0
    }

    Initialize-RunnerIdentity -Tenant $tenant -Repository $repository
    Assert-Setup (($fixture.policies.name -join ',') -ceq 'feature/*,fix/*,doc/*,refactor/*') 'Unexpected runner branch allowlist.'
    Assert-Setup ($fixture.credentials.Count -eq 1 -and
        $fixture.credentials[0].subject -ceq 'repo:example@123/energy@456:environment:runner-e2e') 'Federation must use the reported immutable subject.'
    Assert-Setup ($fixture.api.api.requestedAccessTokenVersion -eq 2 -and $fixture.api.principal.appRoleAssignmentRequired -and
        $fixture.api.identifierUris[0] -ceq "api://$($fixture.api.appId)" -and $fixture.api.appRoles[0].value -ceq 'HomeEnergy.Ci' -and
        $fixture.api.appRoles[0].allowedMemberTypes[0] -ceq 'Application') 'The test API must require its application-only role.'
    Assert-Setup ($fixture.assignments.Count -eq 1 -and $fixture.assignments[0].principalId -ceq $fixture.client.principal.id -and
        $fixture.assignments[0].resourceId -ceq $fixture.api.principal.id -and
        $fixture.assignments[0].appRoleId -ceq $fixture.api.appRoles[0].id) 'The role assignment must target only the test workload and API.'
    $expected = @{
        E2E_TENANT_ID = $tenant; E2E_CLIENT_ID = $fixture.client.appId
        E2E_PRINCIPAL_OBJECT_ID = $fixture.client.principal.id; E2E_API_CLIENT_ID = $fixture.api.appId
    }
    Assert-Setup ($fixture.variables.Count -eq $expected.Count) 'Expected all four environment variables.'
    foreach ($variable in $fixture.variables) {
        Assert-Setup ($expected[$variable.name] -ceq $variable.value) "Unexpected value for $($variable.name)."
    }

    $writes = $fixture.writes
    Initialize-RunnerIdentity -Tenant $tenant -Repository $repository
    Assert-Setup ($fixture.writes -eq $writes) 'A successful rerun must not write anything.'

    $fixture.api.displayName = 'home-energy-api'
    $fixture.client.displayName = 'home-energy-workload'
    Initialize-RunnerIdentity -Tenant $tenant -Repository $repository
    Assert-Setup ($fixture.api.displayName -ceq 'home-energy-ci-api' -and
        $fixture.client.displayName -ceq 'home-energy-ci-workload' -and
        $fixture.writes -eq ($writes + 2)) 'Legacy CI registrations must be renamed with no other writes.'
    $writes = $fixture.writes

    ($fixture.variables | Where-Object name -EQ 'E2E_CLIENT_ID').value = [guid]::Empty.ToString()
    try {
        Initialize-RunnerIdentity -Tenant $tenant -Repository $repository
        throw 'Setup accepted a conflicting environment variable.'
    } catch {
        if ($_.Exception.Message -notlike 'runner-e2e already has a different E2E_CLIENT_ID.*') { throw }
    }
    Assert-Setup ($fixture.writes -eq $writes) 'A conflict must not replace existing configuration.'
    $fixture.policies += @{ name = 'main'; type = 'branch' }
    try {
        Initialize-RunnerIdentity -Tenant $tenant -Repository $repository
        throw 'Setup accepted an unexpected branch policy.'
    } catch {
        if ($_.Exception.Message -notlike 'runner-e2e must allow only these branch patterns:*') { throw }
    }
    Assert-Setup ($fixture.writes -eq $writes) 'Setup must preserve conflicting branch policies for manual review.'

    function Invoke-EntraJson {
        param([string[]]$Arguments)
        if ($Arguments[0] -eq 'account' -and $Arguments[1] -eq 'show') {
            return @{ tenantId = $tenant; user = @{ type = 'user' } }
        }
        if ($Arguments[0] -eq 'ad' -and $Arguments[1] -eq 'app') {
            $nameIndex = [array]::IndexOf($Arguments, '--display-name')
            $name = $Arguments[$nameIndex + 1]
            if ($Arguments[2] -eq 'list') {
                return @($script:applicationFixture.applications | Where-Object displayName -CEQ $name)
            }
            if ($Arguments[2] -eq 'create') {
                $application = @{
                    id = [guid]::NewGuid().ToString()
                    appId = [guid]::NewGuid().ToString()
                    displayName = $name
                    signInAudience = 'AzureADMyOrg'
                    passwordCredentials = @()
                    keyCredentials = @()
                    identifierUris = @()
                    appRoles = @()
                    requiredResourceAccess = @()
                    spa = @{ redirectUris = @() }
                    web = @{ redirectUris = @() }
                    publicClient = @{ redirectUris = @() }
                    api = @{ oauth2PermissionScopes = @() }
                }
                $script:applicationFixture.applications += $application
                $script:applicationFixture.writes++
                return $application
            }
        }
        if ($Arguments[0] -eq 'ad' -and $Arguments[1] -eq 'sp') {
            if ($Arguments[2] -eq 'list' -and $Arguments[3] -eq '--filter' -and
                $Arguments[4] -cmatch "^appId eq '([^']+)'$") {
                return @($script:applicationFixture.principals | Where-Object appId -EQ $Matches[1])
            }
            if ($Arguments[2] -eq 'create' -and $Arguments[3] -eq '--id') {
                $appId = $Arguments[4]
                $application = @($script:applicationFixture.applications | Where-Object appId -EQ $appId)
                if ($application.Count -ne 1 -or ($script:applicationFixture.principals | Where-Object appId -EQ $appId)) {
                    throw 'Service principal creation must target one known application without a principal.'
                }
                $principal = @{ appId = $appId; id = [guid]::NewGuid().ToString() }
                $script:applicationFixture.principals += $principal
                $script:applicationFixture.writes++
                return $principal
            }
        }
        throw "Unexpected mocked Entra request: $($Arguments -join ' ')"
    }

    function Invoke-EntraWrite {
        param([string]$Method, [string]$Uri, [hashtable]$Body)
        if ($Method -cne 'PATCH' -or $Uri -notmatch '/applications/([^/]+)$') {
            throw "Unexpected mocked Graph request: $Method $Uri"
        }
        $applicationId = $Matches[1]
        $application = @($script:applicationFixture.applications | Where-Object id -EQ $applicationId)
        if ($application.Count -ne 1) { throw 'Graph patch did not identify one application.' }
        foreach ($key in $Body.Keys) { $application[0][$key] = $Body[$key] }
        $script:applicationFixture.writes++
    }

    $script:applicationFixture = @{ applications = @(); principals = @(); writes = 0 }
    try {
        Initialize-HomeEnergyApplication -Tenant $tenant
        throw 'Setup accepted a missing origin with no existing SPA.'
    } catch {
        if ($_.Exception.Message -cne 'Specify -ApplicationOrigin when the runtime SPA has no redirect URI configured.') { throw }
    }
    Assert-Setup ($applicationFixture.writes -eq 0) 'Setup must not create incomplete registrations without an origin.'

    Initialize-HomeEnergyApplication -Tenant $tenant -Origin 'https://energy.example.com:8443'
    $apiApplication = @($applicationFixture.applications | Where-Object displayName -EQ 'home-energy-app-api')[0]
    $spaApplication = @($applicationFixture.applications | Where-Object displayName -EQ 'home-energy-app-spa')[0]
    $scope = @($apiApplication.api.oauth2PermissionScopes)[0]
    Assert-Setup ($applicationFixture.applications.Count -eq 2) 'Expected separate production API and SPA registrations.'
    Assert-Setup ($apiApplication.identifierUris[0] -ceq "api://$($apiApplication.appId)" -and
        $apiApplication.api.requestedAccessTokenVersion -eq 2 -and $scope.value -ceq 'access_as_user' -and
        $scope.type -ceq 'User' -and $scope.isEnabled) 'The API must expose the enabled delegated access_as_user scope.'
    Assert-Setup ($spaApplication.spa.redirectUris -contains 'https://energy.example.com:8443/' -and
        $spaApplication.requiredResourceAccess[0].resourceAppId -ceq $apiApplication.appId -and
        $spaApplication.requiredResourceAccess[0].resourceAccess[0].id -ceq $scope.id -and
        $spaApplication.requiredResourceAccess[0].resourceAccess[0].type -ceq 'Scope') 'The SPA must use the origin redirect and request only the API delegated scope.'
    Assert-Setup ($applicationFixture.principals.Count -eq 2 -and
        $apiApplication.appId -in $applicationFixture.principals.appId -and
        $spaApplication.appId -in $applicationFixture.principals.appId) 'The runtime API and SPA must both have service principals.'

    $applicationFixture.principals = @($applicationFixture.principals | Where-Object appId -EQ $spaApplication.appId)
    $applicationWrites = $applicationFixture.writes
    Initialize-HomeEnergyApplication -Tenant $tenant
    Assert-Setup ($applicationFixture.writes -eq ($applicationWrites + 1) -and
        $apiApplication.appId -in $applicationFixture.principals.appId) 'Setup without an origin must repair only the missing API principal.'

    $spaApplication.requiredResourceAccess = @()
    $applicationWrites = $applicationFixture.writes
    Initialize-HomeEnergyApplication -Tenant $tenant
    Assert-Setup ($applicationFixture.writes -eq ($applicationWrites + 1) -and
        $spaApplication.requiredResourceAccess[0].resourceAccess[0].id -ceq $scope.id -and
        ($spaApplication.spa.redirectUris -join ',') -ceq 'https://energy.example.com:8443/') 'Setup without an origin must restore the permission without changing the redirect URI.'

    foreach ($tokenVersion in @(1, $null)) {
        $apiApplication.api.requestedAccessTokenVersion = $tokenVersion
        $applicationWrites = $applicationFixture.writes
        Initialize-HomeEnergyApplication -Tenant $tenant
        Assert-Setup ($applicationFixture.writes -eq ($applicationWrites + 1) -and
            $apiApplication.api.requestedAccessTokenVersion -eq 2 -and
            $apiApplication.api.oauth2PermissionScopes[0].id -ceq $scope.id) 'Setup must patch the API token version without replacing its existing delegated scope.'
    }

    $applicationWrites = $applicationFixture.writes
    Initialize-HomeEnergyApplication -Tenant $tenant -Origin 'https://energy.example.com:8443/'
    Assert-Setup ($applicationFixture.writes -eq $applicationWrites) 'A successful application setup rerun must not write anything.'
    $apiApplication.passwordCredentials = @(@{ keyId = 'unexpected' })
    try {
        Initialize-HomeEnergyApplication -Tenant $tenant -Origin 'https://energy.example.com:8443/'
        throw 'Setup accepted an API registration with a client credential.'
    } catch {
        if ($_.Exception.Message -notlike 'The Home Energy Api registration must be single-tenant and have no client credentials.') { throw }
    }
    Assert-Setup ($applicationFixture.writes -eq $applicationWrites) 'Setup must not modify a conflicting API registration.'
    $apiApplication.passwordCredentials = @()
    foreach ($invalidOrigin in @('http://energy.example.com', 'https://energy.example.com/path', 'https://energy.example.com/?query=1')) {
        try {
            ConvertTo-HomeEnergyApplicationOrigin $invalidOrigin
            throw "Setup accepted invalid application origin '$invalidOrigin'."
        } catch {
            if ($_.Exception.Message -notlike 'ApplicationOrigin must be an HTTPS origin*') { throw }
        }
    }
    Write-Host 'PASS: E2E and runtime app setup, idempotency, origin validation, and conflict handling.'
}
#endregion Main Execution
