---
title: Home Energy Docker preview on Ubuntu
description: Run the Home Energy branch preview behind Docker-based Caddy with automatic image updates.
---

Run one branch preview on an Ubuntu server using Docker Compose and a
systemd user timer. Use the same Docker-based Caddy instance as Home
Maintenance. Caddy serves public HTTPS and forwards requests to Home Energy
over loopback or an optional shared Docker network.

## Prepare the server

1. Install Docker Engine, the Compose v2 plugin, and OpenSSL. Use an amd64 Ubuntu
   host and an operator account that already has Docker access. Run
   `docker login ghcr.io` as that same account if the package is private.
2. Point a dedicated preview hostname at the existing Caddy server. The
   preview publishes its HTTP port only on `127.0.0.1:18084`; confirm that
   port is available. If Caddy cannot reach host loopback, use the optional
   shared Docker network below.
3. Follow the [deployment and sign-in requirements](../README.md#deployment-and-sign-in).
   Use preview SPA and API registrations. Register the exact **SPA** redirect
   URI, such as `https://branch-energy.example.com/`. Caddy manages the TLS
   certificate for the preview hostname.

## Configure and start the preview

From the repository root on Ubuntu:

```bash
config_dir="$HOME/.config/home-energy/docker-preview"
install -d -m 0700 "$config_dir"
cp -n Docker/domains.env.example "$config_dir/domains.env"
cp -n Docker/entra.env.example "$config_dir/entra.env"
chmod 0600 "$config_dir/domains.env" "$config_dir/entra.env"
```

### Optional branch settings

Set `PREVIEW_PROXY_NETWORK=proxy` in `domains.env` if Caddy already joins
that user-defined Docker network. Rerun setup, then set Caddy's upstream to
`home-energy-preview-branch:8080` and reload Caddy. The reconciler attaches
each replacement preview container to the network. Use only a trusted
network: any attached container can reach the HTTP backend directly. If you
change or unset the setting, disconnect the old network manually if the
preview container has not been replaced.

Set `PREVIEW_BRANCH_DATA_DIR=/srv/home-energy-data-branch` to replace the
named volume with an absolute host directory. If the directory is missing,
run `sudo -v` before setup so it can create the directory with mode `0700`
and owner `1654:1654`. Setup does not change an existing directory's
ownership or permissions. Changing this setting does not migrate existing
data; see [backup and restore](../README.md#backup-restore-and-upgrades).

Edit `domains.env` with your hostname (without a port). Edit `entra.env` with your tenant ID, SPA
application ID, API application ID, and the Entra user object ID of the sole
administrator (`PREVIEW_BRANCH_ADMIN_OBJECT_ID`). Use the user's Object ID
in the configured tenant, not an application or service principal ID. Use
only non-secret settings in these files. Add the site block from
[Caddyfile.example](./Caddyfile.example) to the existing Caddy configuration,
replace its hostname, and reload Caddy. Keep Caddy's HTTPS redirects enabled.
The preview allows authentication on its private HTTP upstream and does not
inspect forwarded scheme headers. Never expose the upstream port externally.

Before running setup, select a `PREVIEW_BRANCH_IMAGE` built from a revision that
supports the private HTTP upstream. The browser uses no Entra client secret.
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

On a fresh preview, setup generates a password-protected RSA PFX and a
random password under `~/.config/home-energy/docker-preview/protection/`.
Compose mounts this directory read-only. Setup reuses the files on reruns.
With standard rootful Docker, setup uses `sudo` only to give the container's
group (GID 1654) read access to the generated files.

For an existing deployment, keep the existing data volume and original
`protection.pfx` and `protection-password` pair in the `protection/` directory.
Setup will not generate a new pair for an existing Docker-managed volume.
For Docker with UID or GID remapping, provision the files in that same
directory with the appropriate mapped IDs.

Run setup as the Docker operator, not with `sudo`. Enable lingering for that
account so the timer can run after logout and at boot:

```bash
sudo -v
bash Docker/setup.sh
sudo loginctl enable-linger "$USER"
systemctl --user status home-energy-preview.timer
```

Check `/api/health` at the public HTTPS origin with `curl`, without
disabling certificate verification. Open the same origin in your browser and
verify Entra sign-in with a preview administrator. The internal container
probe checks HTTP on loopback only; it does not verify public certificate
trust or Entra sign-in.

## Update and troubleshoot

```bash
systemctl --user start home-energy-preview.service
journalctl --user -u home-energy-preview.service -n 50 --no-pager
```

Every five minutes the timer pulls `preview-branch`, the moving tag for
the last promoted issue branch. Set `PREVIEW_BRANCH_IMAGE` to a trusted branch tag
or digest to avoid switching branches. A failed pull leaves the existing
container unchanged. A pulled image that fails startup or its health
check is reported in the journal; there is no automatic rollback.

SQLite and Data Protection keys persist in the
`home-energy-preview_preview-data` volume. Keep the protection PFX and
password when recreating the container. Follow the
[backup and restore procedure](../README.md#backup-restore-and-upgrades)
before upgrading or rolling back. Disable the timer first if restoring a
backup or taking an offline copy.

Use the installed Compose file for status, recreation, or teardown:

```bash
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file entra.env --env-file domains.env ps
docker compose --env-file entra.env --env-file domains.env up -d --force-recreate --pull never --wait
```

To stop the preview without deleting its data:

```bash
systemctl --user disable --now home-energy-preview.timer
systemctl --user stop home-energy-preview.service
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file entra.env --env-file domains.env down
```
