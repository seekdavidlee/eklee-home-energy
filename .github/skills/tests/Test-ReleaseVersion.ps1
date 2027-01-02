#!/usr/bin/env pwsh
#Requires -Version 7.4

[CmdletBinding()]
param(
    [string]$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
)

$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $RepoRoot '.github/skills/create-release/scripts/New-Release.ps1'
$uiSource = Join-Path $RepoRoot 'Eklee.HomeEnergy.UI'
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) "release-tests-$([guid]::NewGuid().ToString('N'))"

function gh {
    $global:LASTEXITCODE = 0
    if ($args[0] -eq 'auth') { return 'authenticated' }
    if ($args[-1] -eq 'nameWithOwner,url') { return '{"nameWithOwner":"owner/repo","url":"https://github.com/owner/repo"}' }
    if ($args[-1] -eq 'defaultBranchRef') { return '{"defaultBranchRef":{"name":"main"}}' }
    if ($args[0] -eq 'api' -and $args -contains 'GET') {
        if ($args[-1] -like 'repos/owner/repo/commits/*/pulls?per_page=100') {
            return '[[{"merged_at":"2026-01-01","base":{"ref":"release/2.0.0","repo":{"full_name":"owner/repo"}},"body":"Refs #42"}]]'
        }
        if ($args[-1] -eq 'repos/owner/repo/issues/42') { return '{"number":42}' }
        if ($args[-1] -like 'repos/owner/repo/pulls?state=open*') { return '[[]]' }
    }
    if ($args[0] -eq 'repo') { return 'owner/repo' }
    if ($args -contains '--jq') { return 'true' }
    throw "Unexpected gh invocation: $args"
}

function Assert-Release {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function New-ReleaseFixture {
    param([string]$Name)
    $root = Join-Path $fixtureRoot $Name
    $remote = Join-Path $fixtureRoot "$Name.git"
    $null = New-Item -ItemType Directory -Path (Join-Path $root 'Eklee.HomeEnergy.UI') -Force
    Copy-Item (Join-Path $uiSource 'package.json'), (Join-Path $uiSource 'package-lock.json') (Join-Path $root 'Eklee.HomeEnergy.UI')
    & git init --bare -q $remote
    Push-Location $root
    try {
        & git init -q -b main
        & git config user.name 'Release Test'
        & git config user.email 'release-test@example.invalid'
        & git config core.autocrlf false
        & git add .
        & git commit -qm 'fixture'
        & git remote add origin $remote
        & git push -q -u origin main
        if ($LASTEXITCODE -ne 0) { throw 'Failed to initialize Git fixture.' }
    }
    finally { Pop-Location }
    return $root
}

try {
    . $scriptPath -Version '2.0.0'
    $clean = New-ReleaseFixture 'clean'
    $preview = Invoke-ReleasePreparation -Version '2.0.0' -RepoRoot $clean -WhatIf
    Assert-Release ($preview.WhatIf -and -not $preview.BranchCreated -and -not $preview.VersionCommit) 'Preview must not create the branch or version commit.'
    $result = Invoke-ReleasePreparation -Version '2.0.0' -RepoRoot $clean -Confirm:$false
    Assert-Release ($result.VersionCommit -and $result.BranchPushed -and $result.BranchCheckedOut) 'Clean release must commit, push, and check out the version.'
    Push-Location $clean
    try {
        $package = Get-Content 'Eklee.HomeEnergy.UI/package.json' -Raw | ConvertFrom-Json
        $lock = Get-Content 'Eklee.HomeEnergy.UI/package-lock.json' -Raw | ConvertFrom-Json -AsHashtable
        Assert-Release ($package.version -ceq '2.0.0' -and $lock.version -ceq '2.0.0' -and $lock.packages[''].version -ceq '2.0.0') 'All application version fields must match the release.'
        Assert-Release ((& git rev-parse HEAD) -ceq $result.VersionCommit) 'Checked-out commit must be the version commit.'
        Assert-Release ((& git rev-parse 'origin/release/2.0.0') -ceq $result.VersionCommit) 'Remote branch must contain the version commit.'
        Assert-Release (@(& git status --porcelain).Count -eq 0) 'Clean release must leave a clean worktree.'
        $changed = @(& git diff-tree --no-commit-id --name-only -r $result.VersionCommit)
        Assert-Release ((Get-Content 'VERSION.txt' -Raw) -ceq "2.0.0`n") 'VERSION.txt must match the release.'
        Assert-Release ($changed.Count -eq 3 -and $changed -contains 'VERSION.txt' -and $changed -contains 'Eklee.HomeEnergy.UI/package.json' -and $changed -contains 'Eklee.HomeEnergy.UI/package-lock.json') 'Version commit must contain only release metadata.'

        $prScript = Join-Path $RepoRoot '.github/skills/create-pull-request/scripts/Invoke-PullRequest.ps1'
        $body = Join-Path $fixtureRoot 'body.md'
        Set-Content -LiteralPath $body -Value 'Release notes'
        $pr = @{ RepoRoot = $clean; Title = 'Release 2.0.0'; BodyFile = $body }
        $proposal = & $prScript @pr -Action Preview
        Assert-Release ($proposal.Base -ceq 'main' -and $proposal.Body -ceq "## Issues Closed On Merge`n`nCloses #42`n`nRelease notes") 'Release preview must generate verified closing links.'
        Set-Content -LiteralPath $body -Value 'Changed notes'
        $rejected = $false
        try { & $prScript @pr -Action Create -ExpectedFingerprint $proposal.Fingerprint -WhatIf }
        catch { if ($_.Exception.Message -notlike '*changed since Preview*') { throw }; $rejected = $true }
        Assert-Release $rejected 'Create must reject changed PR text.'

        & git push -q origin HEAD:refs/tags/2.1.0
        Assert-Release ((Get-PreviousReleaseVersion) -ceq '2.1.0') 'A newer stable tag must take precedence over the release branch.'
    }
    finally { Pop-Location }


    $forced = New-ReleaseFixture 'forced'
    [IO.File]::WriteAllText((Join-Path $forced 'local-change.txt'), 'approved local change')
    $forcedPackagePath = Join-Path $forced 'Eklee.HomeEnergy.UI/package.json'
    $forcedPackage = Get-Content -LiteralPath $forcedPackagePath -Raw | ConvertFrom-Json -AsHashtable
    $forcedPackage.version = '8.0.0'
    $forcedPackage | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $forcedPackagePath
    $forcedResult = Invoke-ReleasePreparation -Version '2.0.1' -RepoRoot $forced -Force -Confirm:$false
    Assert-Release ($forcedResult.LocalChangesIncluded -and $forcedResult.LocalChangesCommit -and $forcedResult.VersionCommit) 'Forced release must commit local changes before the version.'
    Push-Location $forced
    try {
        Assert-Release ((& git rev-parse 'HEAD^') -ceq $forcedResult.LocalChangesCommit) 'Version commit must follow the local changes commit.'
        $previousPackage = (& git show 'HEAD^:Eklee.HomeEnergy.UI/package.json' | ConvertFrom-Json)
        Assert-Release ($previousPackage.version -ceq '8.0.0') 'Forced local package changes must be committed before the release version.'
        Assert-Release ((Get-Content 'local-change.txt' -Raw) -ceq 'approved local change') 'Forced release must retain approved local changes.'
        Assert-Release ((Get-Content 'Eklee.HomeEnergy.UI/package.json' -Raw | ConvertFrom-Json).version -ceq '2.0.1') 'Forced release must use the resolved version.'
        $forcedLock = Get-Content 'Eklee.HomeEnergy.UI/package-lock.json' -Raw | ConvertFrom-Json -AsHashtable
        Assert-Release ($forcedLock.version -ceq '2.0.1' -and $forcedLock.packages[''].version -ceq '2.0.1') 'Forced release must synchronize the lockfile.'
        Assert-Release (@(& git status --porcelain).Count -eq 0) 'Forced release must leave a clean worktree.'
    }
    finally { Pop-Location }

    $broken = New-ReleaseFixture 'broken'
    Push-Location $broken
    try {
        & git rm -q 'Eklee.HomeEnergy.UI/package-lock.json'
        & git commit -qm 'remove lockfile'
        & git push -q origin main
        $failed = $false
        try { $null = Invoke-ReleasePreparation -Version '2.0.2' -RepoRoot $broken -Confirm:$false }
        catch { $failed = $_.Exception.Message -like '*no push was attempted*' }
        Assert-Release $failed 'A version update failure must stop before push.'
        Assert-Release ((& git branch --show-current) -ceq 'main') 'A failed version update must not switch branches.'
        $remoteBranch = @(& git ls-remote --heads origin 'refs/heads/release/2.0.2')
        Assert-Release ($remoteBranch.Count -eq 0) 'A failed version update must not push the branch.'
    }
    finally { Pop-Location }
    Write-Output 'PASS: release preview, version commit, push, checkout, forced changes, and failure handling.'
}
finally {
    Remove-Item -LiteralPath $fixtureRoot -Recurse -Force -ErrorAction SilentlyContinue
}