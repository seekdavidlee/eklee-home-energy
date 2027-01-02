---
title: Home Energy Docker previews on Ubuntu
description: Run branch, release, and dev previews behind Docker-based Caddy with automatic image updates.
---

Run all three preview channels on one Ubuntu server using Docker Compose and
a systemd user timer. Each channel has its own hostname and SQLite storage.
Use the same Docker-based Caddy instance as Home Maintenance. Caddy serves
public HTTPS and forwards requests over loopback or a shared Docker network.

| Channel | Default image tag | Loopback upstream | Shared network upstream           |
|---------|-------------------|-------------------|-----------------------------------|
| Branch  | `preview-branch`  | `127.0.0.1:18084` | `home-energy-preview-branch:8080` |
| Release | `preview-release` | `127.0.0.1:18085` | `home-energy-preview-release:8080` |
| Dev     | `preview-dev`     | `127.0.0.1:18086` | `home-energy-preview-dev:8080` |

## Prepare the server

1. Install Docker Engine and the Compose v2 plugin. Use an amd64 Ubuntu
   host and an operator account that already has Docker access. Run
   `docker login ghcr.io` as that same account if the package is private.
2. Point three distinct preview hostnames at the existing Caddy server.
   Confirm that ports `18084` through `18086` are available for the previews.
   If Caddy cannot reach host loopback, use the shared Docker network below.
3. Follow the [deployment and sign-in requirements](../README.md#deployment-and-sign-in).
   Use preview SPA and API registrations. Register each exact **SPA** redirect
   URI, such as `https://branch-energy.example.com/`, on its configured
   SPA registration. Caddy manages the TLS certificates.

## Configure and start the previews

From the repository root on Ubuntu:

```bash
config_dir="$HOME/.config/home-energy/docker-preview"
install -d -m 0700 "$config_dir"
cp -n Docker/domains.env.example "$config_dir/domains.env"
cp -n Docker/entra.env.example "$config_dir/entra.env"
chmod 0600 "$config_dir/domains.env" "$config_dir/entra.env"
```

Set `PREVIEW_BRANCH_DOMAIN`, `PREVIEW_RELEASE_DOMAIN`, and `PREVIEW_DEV_DOMAIN`
in `domains.env` to your hostnames without ports. In `entra.env`, fill in
the tenant ID, SPA application ID, API application ID, and administrator
user object ID for each channel. Use the user's Object ID in the configured
tenant, not an application or service principal ID. Use only non-secret
settings in these files.

Add the site blocks from [Caddyfile.example](./Caddyfile.example) to your
existing Caddy configuration, replace the hostnames, and reload Caddy. Keep
Caddy's HTTPS redirects enabled. The previews allow authentication on the
private HTTP upstream without inspecting forwarded scheme headers. Never
expose the upstream ports externally.

### Optional settings

Set `PREVIEW_PROXY_NETWORK=proxy` in `domains.env` if Caddy already joins
that user-defined Docker network. Rerun setup, then use the shared network
upstreams in the table and reload Caddy. The reconciler attaches each
replacement preview container to the network. Use only a trusted network:
any attached container can reach the HTTP backends directly. If you change
or unset the setting, disconnect the old network manually from any preview
container that has not been replaced.

Set `PREVIEW_BRANCH_DATA_DIR=/srv/home-energy-data-branch` to replace the
named volume with an absolute host directory. If the directory is missing,
run `sudo -v` before setup so it can create the directory with mode `0700`
and owner `1654:1654`. Setup does not change an existing directory's
ownership or permissions. Changing this setting does not migrate existing
data; see [backup and restore](../README.md#backup-restore-and-upgrades).

Use `PREVIEW_BRANCH_IMAGE`, `PREVIEW_RELEASE_IMAGE`, or `PREVIEW_DEV_IMAGE`
to pin a channel to a trusted tag or digest. Use an image that supports the
private HTTP upstream and no longer requires a storage protection certificate.
Do not use production TCC credentials for preview testing. Saving an account
does not start collection, but a connection test that finds a thermostat
starts polling. See [thermostat setup](../README.md#honeywell-tcc-thermostat-collection)
for setup and data protection requirements.

### Upgrade an existing preview

Add the required `PREVIEW_RELEASE_*` and `PREVIEW_DEV_*` hostname and Entra
settings to the existing configuration files before rerunning setup. Use the
example files as a reference without overwriting the existing branch settings.
Add the new Caddy sites. The branch keeps its existing port, storage, and
optional proxy alias. If the branch image override points to `preview-release`
or `preview-dev`, remove that override to return the branch deployment to
`preview-branch`. The new channels start with empty data volumes.

If upgrading from the original shared-network preview, remove `PREVIEW_CADDY_IP`.
Keep `PREVIEW_PROXY_NETWORK` to continue using the shared network, or unset it
and switch Caddy to `127.0.0.1:18084`.
If upgrading from a preview that used server-side sign-in, update the public
Entra IDs and remove the old `entra-client-secret` file when no deployment
uses it. If moving from direct HTTPS, omit `PREVIEW_BIND_IP` and
`PREVIEW_HTTPS_PORT` and add the Caddy settings. Home Energy no longer
needs the TLS files.

If upgrading from a single `preview.env`, move its settings as follows
before rerunning setup. The old file is no longer read.

| Old setting             | New file      | New setting                    |
|-------------------------|---------------|--------------------------------|
| `PREVIEW_DOMAIN`        | `domains.env` | `PREVIEW_BRANCH_DOMAIN`        |
| `PREVIEW_IMAGE`         | `domains.env` | `PREVIEW_BRANCH_IMAGE`         |
| `PREVIEW_PROXY_NETWORK` | `domains.env` | `PREVIEW_PROXY_NETWORK`        |
| `PREVIEW_TENANT_ID`     | `entra.env`   | `PREVIEW_BRANCH_TENANT_ID`     |
| `PREVIEW_CLIENT_ID`     | `entra.env`   | `PREVIEW_BRANCH_SPA_CLIENT_ID` |
| `PREVIEW_API_CLIENT_ID` | `entra.env`   | `PREVIEW_BRANCH_API_CLIENT_ID` |

Use the SPA registration's ID for `PREVIEW_BRANCH_SPA_CLIENT_ID`, not the
ID of an old server-side sign-in registration. Set
`PREVIEW_BRANCH_ADMIN_OBJECT_ID` even if an earlier image used an Entra app
role; role assignment alone does not grant access.

For an existing deployment, keep the existing data volume. The new Compose
file no longer mounts the `protection/` directory. Keep the original files
with any pre-upgrade backup you intend to use for rollback.

### Start and verify

Run setup as the Docker operator, not with `sudo`. Enable lingering for that
account so the timer can run after logout and at boot:

```bash
bash Docker/setup.sh
sudo loginctl enable-linger "$USER"
systemctl --user status home-energy-preview.timer
```

Check `/api/health` at each public HTTPS origin with `curl`, without
disabling certificate verification. Verify Entra sign-in at each origin
with its preview administrator. The internal probes check HTTP on loopback
only; they do not verify public certificate trust or Entra sign-in.

## Update and troubleshoot

```bash
systemctl --user start home-energy-preview.service
journalctl --user -u home-energy-preview.service -n 50 --no-pager
```

Every five minutes the timer reconciles all three previews independently.
The default tags track the last promoted issue branch (`preview-branch`),
the highest versioned release branch (`preview-release`), and `main`
(`preview-dev`). A failed pull leaves that channel's container unchanged
without blocking the others. Startup and health check failures are
reported in the journal; there is no automatic rollback. If the initial
reconciliation fails, setup reports the failure and still enables the timer
so it can retry.

SQLite persists in `home-energy-preview_preview-data` for branch (unless
using a host directory), `home-energy-preview_preview-release-data` for
release, and `home-energy-preview_preview-dev-data` for dev. Follow the
[backup and restore procedure](../README.md#backup-restore-and-upgrades)
before upgrading or rolling back. Disable the timer first if restoring a
backup or taking an offline copy.

Use the installed Compose file for status, recreation, or teardown:

```bash
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file entra.env --env-file domains.env ps
docker compose --env-file entra.env --env-file domains.env up -d --force-recreate --pull never --wait
```

To stop all previews without deleting their data:

```bash
systemctl --user disable --now home-energy-preview.timer
systemctl --user stop home-energy-preview.service
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file entra.env --env-file domains.env down
```
