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
                $app = if ($name -ceq 'home-energy-api' -or $name -ceq "$repository runner-e2e API") { $api }
                elseif ($name -ceq 'home-energy-workload' -or $name -ceq "$repository runner-e2e workload") { $client }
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
                    $api.appRoles = $body.appRoles
                    $api.identifierUris = $body.identifierUris
                    $api.api = $body.api
                }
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
    Write-Host 'PASS: runner-e2e setup, immutable subject, idempotency, and conflict handling.'
}
#endregion Main Execution
