---
title: Home Energy
description: Run, validate, and recover the standalone Home Energy service.
---

Home Energy serves a React dashboard and API from one ASP.NET Core
process. It starts with no integration keys or thermostat account and does not
collect energy usage or calculate bills. Optional Honeywell TCC thermostat
collection is off by default. `GET /api/health` remains anonymous and returns
`{"status":"ok"}`.

## Development

Use .NET 10 and Node.js 24 (24.2 or later). From the repository root:

```sh
dotnet run --project Eklee.HomeEnergy --urls http://127.0.0.1:5080
```

In a second terminal:

```sh
cd Eklee.HomeEnergy.UI
npm ci --ignore-scripts
npm run dev
```

Open the URL printed by Vite. Its development server proxies `/api` to port
5080. This HTTP setup checks connectivity only. To use sign-in or an
integration key, access ASP.NET Core directly over HTTPS. The production image
serves both the compiled UI and the API from the same origin.

## Deployment and sign-in

To run branch, release, and dev previews side by side on Ubuntu with
Docker-based Caddy and automatic image refresh, use the
[Docker Compose setup](./Docker/README.md).

To create or update the runtime SPA and API app registrations, sign in to Azure
CLI as a user with Entra application permissions, then run:

```powershell
.\Deployment\Setup-Maintainer.ps1 -ConfigureApplication -TenantId $tenantId -ApplicationOrigin 'https://energy.example.com:8443/' -WhatIf
.\Deployment\Setup-Maintainer.ps1 -ConfigureApplication -TenantId $tenantId -ApplicationOrigin 'https://energy.example.com:8443/'
```

The script creates or reuses the single-tenant `home-energy-app-spa` and
`home-energy-app-api` registrations and their service principals, configures
the SPA redirect URI and API delegated scope, and adds that scope as a SPA
permission. Rerunning setup also sets the API's requested access token version
to `2` without replacing its existing delegated scope. If Microsoft Entra
returns `AADSTS650052` for a missing service principal, verify the configured
tenant and application IDs, then rerun setup in that tenant. If the SPA already
has a redirect URI, omit
`-ApplicationOrigin` to leave all redirect URIs unchanged:

```powershell
.\Deployment\Setup-Maintainer.ps1 -ConfigureApplication -TenantId $tenantId
```

Supply `-ApplicationOrigin` to configure the first redirect URI or add a new
one. `-WhatIf` previews the operation. The script does not grant tenant
consent, create a client secret, or deploy the service. Grant consent if your
tenant requires it.

1. Create two single-tenant Microsoft Entra registrations, one for the SPA
   and one for the API, using the script above or the Entra portal. Ensure
   both have service principals under Enterprise applications. On the SPA,
   use a **Single-page application** redirect URI for the public origin with a
   trailing slash. Do not create a client secret or enable implicit grants.
   On the API, set the requested access token version to `2` and expose the
   delegated scope `api://<API application ID>/access_as_user`. Add that
   delegated permission to the SPA and grant consent as required by the tenant.
   Find the administrator's user **Object ID** in that tenant
   and set `Entra__AllowedUserObjectId`. Only that user can administer Home
   Energy. The API requires both the delegated scope and a matching user
   object ID. No Entra app role is required for administration.
   **Sign out** clears Home Energy's browser session, not the Microsoft session.
2. For a direct HTTPS deployment, provide a TLS certificate and private key
   for Kestrel. Mount them read-only with access limited to the container
   user and deployment operators. Keep secrets out of client builds,
   command lines, and logs.
3. Use a persistent volume for `/data`. An existing volume or bind mount
   must be writable by the non-root container user `app` (UID 1654).
   Run one service instance per data directory. Set `AllowedHosts` to the
   deployment hostname.

Example using a named volume and a host directory of mounted secrets. Set
`Entra__TenantId`, `Entra__ClientId` (SPA), `Entra__ApiClientId`, and
`Entra__AllowedUserObjectId` in the operator shell before starting:

```sh
docker volume create home-energy-data
docker run -d --name home-energy -p 8443:8443 \
  --mount type=volume,src=home-energy-data,dst=/data \
  --mount type=bind,src=/secure/home-energy,dst=/run/home-energy,readonly \
  -e ASPNETCORE_URLS=https://+:8443 -e AllowedHosts=energy.example.com \
  -e Kestrel__Certificates__Default__Path=/run/home-energy/tls.pem \
  -e Kestrel__Certificates__Default__KeyPath=/run/home-energy/tls-key.pem \
  -e Entra__TenantId -e Entra__ClientId -e Entra__ApiClientId \
  -e Entra__AllowedUserObjectId \
  home-energy:local
```

By default, sign-in and integration-key requests require HTTPS directly to
Kestrel. To use TLS termination instead, follow the
[Caddy setup](./Docker/README.md). The preview sets
`ReverseProxy__PrivateHttpUpstream=true` to allow authentication over the
private HTTP upstream. Caddy enforces public HTTPS; do not enable this
setting on an externally reachable HTTP listener. With no Entra settings, the app still serves its
connectivity page and health endpoint, but sign-in and administration are disabled.
When upgrading from server-side sign-in, configure the new SPA and API
registrations, remove `Entra__ClientSecretFile` from the deployment, and
sign in again. Keep the existing volume.

## Settings and integration keys

Home Energy follows Home Maintenance's Material UI theme, centered Microsoft
sign-in screen, and signed-in navigation. The **Dashboard** shows API
connectivity; it does not display energy readings. Only the verified
administrator sees **Settings** in the main navigation.

An administrator signs in and opens **Settings > Integrations**
(`/settings/integrations`) to generate or revoke named integration keys. Existing `/?settings=integrations`
bookmarks redirect to the new page.
Key creation times are displayed in the browser's local time zone.

Copy a new key before dismissing its confirmation. The creation response is
not cacheable. SQLite stores only a verification digest and metadata: ID,
name, three-character prefix, creation time, and whether the key is revoked.
Do not put the key in URLs or configure request/response logging to capture
credentials. Send `Authorization: Bearer <key>` over HTTPS to the existing
`GET /api/integration/status` endpoint for a credential-only check. The
response is `{"status":"ok"}` and contains no readings. Use the `IntegrationKey`
scheme for the feed below. Missing, invalid, or revoked keys receive `401`.
An integration key does not grant browser or admin access.

To rotate a key, generate a replacement, update the consumer's secret store,
verify the status request over HTTPS, and then revoke the old key. Revoke a
suspected exposed key immediately. Revocation takes effect on subsequent
requests; the old key's metadata remains visible.

See [HomeEnergy.http](./Eklee.HomeEnergy/HomeEnergy.http) for request examples.

## HomeApp read-only feed

Create a named key for HomeApp under **Settings > Integrations**. From the
HomeApp server, send `Authorization: IntegrationKey <key>` to the Home Energy
HTTPS origin. Keep the key in protected server-side settings, not in browser
code, URLs, or logs. For Caddy, use the [private upstream setup](./Docker/README.md)
and keep the HTTP listener unreachable from untrusted clients. Forwarding an
`X-Forwarded-Proto: https` header to a direct HTTP listener does not enable
authentication. Feed responses use `Cache-Control: no-store`.

| Route                   | Response |
|-------------------------|----------|
| `GET /api/dashboard`    | `generatedAt`, `thermostats`, and `runtime` in one response. Use this for connectivity checks and routine polling. |
| `GET /api/thermostats`  | `generatedAt`, `enabled`, `devices`, `error`, and `weatherError`. Each device has `id`, `name`, and its `latest` observation or `null`. |
| `GET /api/hvac/runtime` | `generatedAt`, `date`, `timeZone`, and `devices`. Each device has `id`, `name`, and `total`, which contains estimated `heating`, `cooling`, and `idle` minutes or is `null` when no interval is covered. |

`generatedAt` is the response snapshot time, not the reading time. A `latest`
record has an ISO 8601 `observed` timestamp, `temperature` in the associated
`unit` (`C` or `F`), `humidity` in percent, `outdoorCelsius` in degrees Celsius,
and string `mode` and `activity`. Unknown humidity, outdoor temperature,
mode, or activity is `null`. For example:

```json
{
  "observed": "2027-01-02T13:55:00+00:00",
  "temperature": 68,
  "unit": "F",
  "humidity": 40,
  "mode": "Heat",
  "activity": "Heating",
  "outdoorCelsius": null,
  "stale": false
}
```

For current status, use `latest.stale` as well as `observed`. A failed or
incomplete poll, or an observation older than five minutes and 30 seconds,
can make a saved reading stale. An empty `devices` array with `enabled: false`
means collection is off, not zero usage. `enabled: true` with no observations
means no reading is available yet. `error` and `weatherError` are nullable
collector warnings returned with `200`; for example, a partial poll can report
`"error": "Could not read all thermostats from Honeywell TCC. Check the account and provider connectivity."`
while returning saved observations. Weather errors do not invalidate indoor data.

Runtime covers the current local day in `timeZone` and includes saved intervals
for the current account even after collection stops. The totals are estimates,
not metered energy or cost. A `null` total means no coverage. A zero within a
non-null total means none of the covered minutes were spent in that activity.

A missing, invalid, or revoked key returns `401` with
`WWW-Authenticate: IntegrationKey`. A dashboard read that overlaps a settings
change can return `409` Problem Details with
`"detail": "Thermostat settings changed while reading the dashboard. Retry the request."`
An unexpected API failure returns `500` instead of empty readings.

The [separate HomeApp change](https://github.com/seekdavidlee/homeapp/issues/69)
owns the HTTPS origin, protected key, polling interval, connection test,
enable/disable setting, and link back to the Home Energy UI. On a failed
refresh, retain the last successful summary and mark it stale. Clear the
summary when the origin or key changes and clear the refresh warning after a
successful request. Keep the legacy HomeApp integration available until cutover
is verified.

## Honeywell TCC thermostat collection

1. As the administrator, open **Settings > Thermostats**, save the Honeywell
   Total Connect Comfort (TCC) username and password, and use **Test connection
   and discover devices** to start polling. Polling starts immediately if the
   test finds at least one thermostat. Saving the account, a failed test, or an
   empty device list leaves collection off. Select **Stop collection** before
   retesting or replacing the account.
2. To include outdoor temperature, enter a five-digit US ZIP code, select
   **Look up ZIP code**, confirm the city and state, then select **Save weather
   location**. Like HomeApp, Home Energy sends the ZIP code to Open-Meteo for
   lookup and uses the confirmed location's representative coordinates for
   weather requests. It does not send TCC credentials to Open-Meteo. Only the
   coordinates are saved; existing coordinates are kept until replaced or
   cleared. Skip this step or select **Clear weather location** for indoor-only
   collection. A failed weather request does not prevent indoor collection.

Home Energy polls independently of HomeApp. It does not stop HomeApp, import
its history, or change its general weather features. The former
`Thermostats__AllowCollection` setting is no longer used. On upgrade, any
account with collection already enabled starts polling even if the former
setting was unset or `false`.

The server polls TCC at startup if already enabled, then on a five-minute
schedule without a browser. Stopping collection prevents in-flight readings
from being saved. Weather location changes take effect by the next scheduled
poll. Use **Refresh status** in settings to check collection status and
provider, weather, or storage errors. View saved readings on the dashboard.
Past readings are marked stale after a failed or incomplete poll, when
collection is disabled or awaiting a successful poll, or when they are more
than five minutes and 30 seconds old. Missing readings are not recorded as zero
or idle. Missing humidity, mode, activity, and outdoor temperature are unknown.
Runtime estimates are bounded by consecutive saved readings with known
activity; they do not bridge missing samples, settings changes, or restarts.

The administrator dashboard shows up to three saved readings per thermostat
for the currently saved account, newest first. It refreshes every 30 seconds
and shows stale readings and collector errors. It shows **No thermostat
configured** when collection is disabled, and distinguishes that state from
enabled collection awaiting its first valid sample. Saving an account starts
a new history scope; earlier samples stay in storage but are not shown.
Samples collected before account scoping was added also stay in storage but
are not shown because Home Energy cannot confirm which account they belong to.

The thermostat API at `/api/admin/thermostats` requires the same administrator
authorization as integration-key management. `GET` returns the settings and
latest stored device readings without credentials. `GET /recent-readings`
returns the active account's dashboard readings with freshness and collector
errors only while collection is enabled. `PUT /account` saves
credentials. `POST /test` discovers devices with the saved account while
collection is off and starts collection when it finds a device.
`GET /weather-locations?zip=02108` looks up matching US cities and
states without saving a location. `PUT /collection` stops collection with `{"enabled":false}` or
updates the optional coordinates when `enabled` is omitted. Integration keys
cannot call any of these routes.

## HVAC runtime reports

As the administrator, select **HVAC runtime reports** (`/hvac-runtime-reports`)
in the top navigation between **Dashboard** and **Settings**.
Pick a date and view that day's hourly buckets, its Monday-start week, or its
calendar month. The report defaults to today's date in the home time zone.
Skipped daylight-saving hours are omitted, and repeated hours show their UTC
offsets. Clock changes can create partial hours; a skipped calendar date has
no buckets. To set the home time zone,
set `Thermostats__HomeTimeZone` on the
service to a time-zone ID such as `America/Chicago` and restart. If omitted,
the service uses its host time zone (typically UTC in a container).

Use the thermostat checkboxes to compare estimated heating, cooling, and idle
minutes. Runtime bars show known activity as a fraction of each bucket's
elapsed time. No coverage means no bounded interval was recorded; a zero for
one activity in a covered bucket means none of the known time was assigned to
it. Positive runtimes below 0.01 minutes display as `<0.01 min`.
Gaps stay unknown: only consecutive readings with known activity at both
ends and no more than five minutes and 30 seconds apart contribute. Estimates
use the earlier reading's activity and split it at bucket boundaries. They
are not metered energy or billed cost.

Temperature markers and values show bucket-average indoor and outdoor
temperatures in degrees Celsius. Outdoor samples are counted once per poll,
even when several thermostats report. Unavailable temperatures are not shown
as zero. Reports use only the current account's saved data, even when collection
is stopped. No HomeApp history is imported and no database migration is needed.

The administrator endpoint `GET /api/admin/thermostats/runtime-report` accepts
optional `date` (`yyyy-MM-dd`, years 2 through 9998) and `period` (`daily`,
`weekly`, or `monthly`). Invalid values return `400`. Each device's `runtime`
and `indoorCelsius` arrays and the shared `outdoorCelsius` array align with
`buckets`, which supplies labels and elapsed minutes. Runtime values and totals
are in minutes; `null` indicates missing coverage or temperature.
See [HomeEnergy.http](./Eklee.HomeEnergy/HomeEnergy.http) for examples.

## Backup, restore, and upgrades

1. Stop the container and make an offline copy of the entire `/data` volume,
   including `home-energy.db`, any SQLite sidecars, and `protection-keys/`.
   Do not copy just the database while the service is running.
2. Protect the backup. TCC credentials are encrypted in SQLite with ASP.NET Core
   Data Protection. Restrict access to the data volume and backups: the
   `protection-keys/` directory can decrypt those credentials and must be retained
   across container replacements. Preserve your deployment configuration and
   other secret files separately.
3. Restore the complete backup into a clean volume with the original
   ownership and permissions. Start the compatible image and check health
   and key access. Restored settings can start thermostat polling at startup.
   If the restored instance should not poll, keep it isolated from Honeywell TCC
   until you select **Stop collection**. A restore reverts revocations to the snapshot date;
   keep the restored service off the integration network until you verify or
   rotate keys that may have been revoked since the backup.

Keep the same volume when replacing the container. Take an
offline backup before changing the image version. Add SQLite schema changes as
new UTC `yyyyMMddHHmmss` directories containing `push.sql` and `rollback.sql` under
[`Eklee.HomeEnergy/database`](./Eklee.HomeEnergy/database). On startup the
service applies pending scripts in order in one transaction, records them in
`SchemaMigrations`, and refuses unrecognized migration history. The first
deployment starts with a fresh data directory; pre-release SQLite databases
are not upgraded. Rollback scripts are not applied automatically. The initial
rollback drops the integration keys table and deletes all issued keys. To roll
back a deployment without discarding data, restore the pre-upgrade backup
and use the matching image version.

## Validation

Run from the repository root with PowerShell 7.4+, Git, Bash, curl and jq:

```sh
dotnet build Eklee.HomeEnergy -c Release
dotnet test Eklee.HomeEnergy.Tests -c Release
(cd Eklee.HomeEnergy.UI && npm ci --ignore-scripts && npm run lint && npm test && npm run build)
bash .github/scripts/check-version.sh "$(git branch --show-current)"
pwsh -NoProfile -File .github/skills/tests/Test-CommitAndPush.ps1
pwsh -NoProfile -File .github/skills/tests/Test-ReleaseVersion.ps1
pwsh -NoProfile -File .github/scripts/Test-SetupMaintainer.ps1
docker build -t home-energy:local .
bash .github/scripts/smoke-test.sh home-energy:local
```

The smoke test starts a temporary container, verifies the API and page, then
removes the container. The .NET tests exercise delegated bearer authorization, integration
keys over real loopback HTTPS, and backup and restore with isolated SQLite
storage. Thermostat checks use simulated TCC and Open-Meteo responses to verify
discovery, partial and failed polls, storage failure, recovery, and restart.
These checks do not require or contact an Entra tenant. To browse the
image without sign-in at `http://127.0.0.1:8080`:

```sh
docker run --rm -p 127.0.0.1:8080:8080 home-energy:local
```

### Chromium and the Entra test identity

CI runs .NET, UI, and automation/container checks in separate jobs. Before an
issue-branch preview can publish, Chromium also exercises the signed-in UI
against a local HTTPS test host with disposable SQLite storage. Like Home
Maintenance, the CI job uses GitHub OIDC to obtain a live Entra workload
token. Only the test uses that identity to authorize the browser scenario.
Chromium uses a simulated Entra authorization-code exchange and test-issued
delegated tokens against the real API. The published app does not accept the
workload token for administrator access.

Before the first preview push, use [Setup-Maintainer.ps1](./Deployment/Setup-Maintainer.ps1)
with PowerShell 7.4+. Sign in to Azure CLI as a user who can create Entra
apps and grant application permissions in the test tenant, and sign in to
GitHub CLI with repository administration access.

```powershell
.\Deployment\Setup-Maintainer.ps1 -E2eOnly -TenantId $tenantId -WhatIf
.\Deployment\Setup-Maintainer.ps1 -E2eOnly -TenantId $tenantId
```

Set `$tenantId` to your test tenant's GUID. Use `-GitHubRepository owner/name`
if setting up a different Home Energy repository. The script creates or
reuses a dedicated single-tenant workload and test API, grants the workload
the `HomeEnergy.Ci` application role, and sets up GitHub OIDC federation.
It restricts `runner-e2e` to `feature/*`, `fix/*`, `doc/*`, and `refactor/*`
and sets the `E2E_TENANT_ID`, `E2E_CLIENT_ID`, `E2E_PRINCIPAL_OBJECT_ID`, and
`E2E_API_CLIENT_ID` environment variables. It does not deploy the app or
grant access to Azure resources or production APIs.
The dedicated E2E registrations are named `home-energy-ci-api` and
`home-energy-ci-workload`. Setup renames the previous CI registrations in
place, preserving their client IDs.

Restrict branch writes to trusted contributors and require environment
approval for unreviewed changes. Setup preserves existing protection rules
and stops rather than replacing conflicting policies, registrations, or
variables. The preview job fails if the identity is missing or unauthorized.

To run the same browser scenario locally without Entra, build the UI as
above, then run these commands from the repository root in PowerShell:

```powershell
dotnet build Eklee.HomeEnergy.Tests -c Release
pwsh -NoProfile -File Eklee.HomeEnergy.Tests/bin/Release/net10.0/playwright.ps1 install chromium
$env:HOME_ENERGY_E2E = 'local'
$env:E2E_WEB_ROOT = (Resolve-Path Eklee.HomeEnergy.UI/dist).Path
dotnet test Eklee.HomeEnergy.Tests -c Release --no-build --filter 'FullyQualifiedName~GivenAdminSession_WhenKeyIsCreatedInChromium'
```

## Branches and releases

1. Use [create-release](.github/skills/create-release/SKILL.md) to prepare
   `release/MAJOR.MINOR.PATCH` from `origin/main`. The version in `VERSION.txt`
   must match the branch, frontend package and lockfile.
2. Branch issue work from the selected release tip, for example
   `feature/1-energy-history`. Keep names under 50 characters. Include
   a standalone `Refs #1` in issue commits and the issue PR body. Squash merge
   into the release branch. Automatic routing skips published stable releases.
3. Open a same-repository release PR into `main`. The
   [PR skill](.github/skills/create-pull-request/SKILL.md) generates verified
   `Closes #1` links for the release merge. Approve the final preview and
   Balanced Copilot review together, or opt out of review. Review the CI, CodeQL and
   promotion checks before merging. The validation workflow reports invalid
   PR sources; it is not a required branch check unless configured in GitHub.
4. After the release PR is merged, promotion validates the merge commit,
   tags it with the bare version, and publishes
   `ghcr.io/seekdavidlee/eklee-home-energy:MAJOR.MINOR.PATCH`. The GitHub
   Release includes a deployment manifest with the immutable image digest.
   Actions needs package and contents write access for publication. Check
   package visibility before pulling from another host.

### Container previews

Pushes to `feature/`, `fix/`, `doc/`, and `refactor/` branches publish to
`ghcr.io/seekdavidlee/eklee-home-energy` after CI passes. The CI run summary
lists `branch-<normalized-branch>-<12-character-hash>` for the branch preview
and `sha-<full-commit-sha>` for selecting a specific commit.

After publishing, CI points the shared `preview-branch` tag at the tested
image digest without rebuilding. The tag moves to whichever issue branch
most recently completed promotion. Use the branch or commit tag if you don't
want to switch branches when another preview is promoted.

```sh
docker pull ghcr.io/seekdavidlee/eklee-home-energy:preview-branch
```

Pushes to `main` publish `latest` and update `preview-dev`. The first release
merge brings the application and CI workflow to `main`; until then,
`preview-dev` is unavailable. Pushes to
`release/MAJOR.MINOR.PATCH` publish `release-MAJOR.MINOR.PATCH-<12-character-hash>`.
Only the highest versioned release branch can update `preview-release`, so
an older release branch cannot replace the shared release preview. Both
channels also publish a commit tag and require CI validation and a container
smoke test. The Entra Chromium gate remains specific to issue branches.

Pull requests do not publish previews. `latest` is a development tag, not a
stable release. Stable version tags are published only by release promotion.
