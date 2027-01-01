---
title: Home Energy
description: Run, validate, and recover the standalone Home Energy service.
---

Home Energy serves a React connectivity page and API from one ASP.NET Core
process. It starts with an empty SQLite database, a UTC time zone, and no
integration keys or provider secret. It does not collect energy readings,
poll thermostats, or calculate bills. HomeApp remains responsible for existing
readings. `GET /api/health` remains anonymous and returns `{"status":"ok"}`.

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

1. Register a single-tenant Microsoft Entra ID application. Add a **Web**
   redirect URI matching the public origin exactly, for example
   `https://energy.example.com:8443/signin-oidc`. Create an app role for users
   with the exact value `HomeEnergy.Admin`, and assign it to administrators
   in the enterprise application. Other signed-in tenant users cannot access
   the admin screen or APIs. Role changes take effect after a new local
   session; sessions expire after one hour. **Sign out** ends the local
   session, not the Microsoft browser session.
2. Provide a TLS certificate and private key for Kestrel. Also provide a
   separate password-protected RSA PFX and its password file for encrypting
   the ASP.NET Core Data Protection keys. Mount these files and the Entra
   client secret file read-only. Give the container user access without
   granting access to other host users. Keep secrets out of client builds,
   command lines, and logs.
3. Use a persistent volume for `/data`. An existing volume or bind mount
   must be writable by the non-root container user `app` (UID 1654).
   Run one service instance per data directory. Set `AllowedHosts` to the
   deployment hostname.

Example using a named volume and a host directory of mounted secrets. Set
`Entra__TenantId` and `Entra__ClientId` in the operator shell before starting:

```sh
docker volume create home-energy-data
docker run -d --name home-energy -p 8443:8443 \
  --mount type=volume,src=home-energy-data,dst=/data \
  --mount type=bind,src=/secure/home-energy,dst=/run/home-energy,readonly \
  -e ASPNETCORE_URLS=https://+:8443 -e AllowedHosts=energy.example.com \
  -e Kestrel__Certificates__Default__Path=/run/home-energy/tls.pem \
  -e Kestrel__Certificates__Default__KeyPath=/run/home-energy/tls-key.pem \
  -e Entra__TenantId -e Entra__ClientId \
  -e Entra__ClientSecretFile=/run/home-energy/entra-client-secret \
  -e Storage__ProtectionCertificatePath=/run/home-energy/protection.pfx \
  -e Storage__ProtectionCertificatePasswordFile=/run/home-energy/protection-password \
  home-energy:local
```

HTTPS must reach Kestrel itself. An HTTP upstream behind TLS termination,
including one with an `X-Forwarded-Proto` header, cannot use integration keys
or sign in. With no Entra settings, the app still serves its connectivity
page and health endpoint, but browser sign-in and administration are disabled.

## Settings and integration keys

An administrator signs in and opens **Settings > Integrations** to set the
IANA time zone, manage a write-only provider secret, or generate named keys.
The time zone is used for displaying key creation times. No provider consumes
the stored secret in this release. The service encrypts it before writing it
to SQLite; the API returns only whether a secret is configured.

Copy a new key before dismissing its confirmation. The creation response is
not cacheable. SQLite stores only a verification digest and metadata: ID,
name, three-character prefix, creation time, and whether the key is revoked.
Do not put the key in URLs or configure request/response logging to capture
credentials. Send it as `Authorization: Bearer <key>` only to
`GET /api/integration/status` over HTTPS. The response is `{"status":"ok"}`;
it contains no readings. Missing, invalid, or revoked keys receive `401`.
An integration key does not grant browser or admin access.

To rotate a key, generate a replacement, update the consumer's secret store,
verify the status request over HTTPS, and then revoke the old key. Revoke a
suspected exposed key immediately. Revocation takes effect on subsequent
requests; the old key's metadata remains visible.

See [HomeEnergy.http](./Eklee.HomeEnergy/HomeEnergy.http) for request examples.

## Backup, restore, and upgrades

1. Stop the container and make an offline copy of the entire `/data` volume,
   including `home-energy.db`, any SQLite sidecars, and the `keys/` directory.
   Do not copy just the database while the service is running.
2. Protect the backup and retain the original protection PFX and its password
   in separate secure storage. You need them to decrypt the saved Data
   Protection key ring. Preserve your deployment configuration and secret
   files separately.
3. Restore the complete backup into a clean volume with the original
   ownership and permissions. Start the compatible image with the original
   protection certificate. Check health, the saved time zone and secret
   status, and key access. A restore reverts revocations to the snapshot date;
   keep the restored service off the integration network until you verify or
   rotate keys that may have been revoked since the backup.

Keep the same volume and certificate when replacing the container. Take an
offline backup before changing the image version. The service applies SQLite
schema changes in a transaction on startup and refuses unsupported newer
schemas. Without a readable key ring, it refuses to start if a protected
provider secret exists. For a rollback across schema versions, restore the
pre-upgrade backup and use the matching image version.

## Validation

Run from the repository root with PowerShell 7.4+, Git, Bash, curl and jq:

```sh
dotnet build Eklee.HomeEnergy -c Release
dotnet test Eklee.HomeEnergy.Tests -c Release
(cd Eklee.HomeEnergy.UI && npm ci --ignore-scripts && npm run build)
bash .github/scripts/check-version.sh "$(git branch --show-current)"
pwsh -NoProfile -File .github/skills/tests/Test-CommitAndPush.ps1
pwsh -NoProfile -File .github/skills/tests/Test-ReleaseVersion.ps1
docker build -t home-energy:local .
bash .github/scripts/smoke-test.sh home-energy:local
```

The smoke test starts a temporary container, verifies the API and page, then
removes the container. The .NET tests exercise cookie authorization, integration
keys over real loopback HTTPS, and backup and restore with isolated SQLite
storage. The tests do not require or contact an Entra tenant. To browse the
image without sign-in at `http://127.0.0.1:8080`:

```sh
docker run --rm -p 127.0.0.1:8080:8080 home-energy:local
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
