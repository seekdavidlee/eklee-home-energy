---
title: Home Energy Docker preview on Ubuntu
description: Run the Home Energy branch preview behind Docker-based Caddy with automatic image updates.
---

Run one branch preview on an Ubuntu server using Docker Compose and a
systemd user timer. Use the same Docker-based Caddy instance as Home
Maintenance. Caddy serves public HTTPS and forwards requests over the shared
Docker network. Home Energy does not publish a host port.

## Prepare the server

1. Install Docker Engine and the Compose v2 plugin. Use an amd64 Ubuntu
   host and an operator account that already has Docker access. Run
   `docker login ghcr.io` as that same account if the package is private.
2. Point a dedicated preview hostname at the existing Caddy server. Use
   the existing user-defined bridge network that Caddy uses to reach
   upstream containers. Assign Caddy a fixed IP on that network in its
   own Docker configuration so it retains the address when recreated.
   Reserve that address outside the network's dynamic allocation range.
   Only attach trusted containers to this network.
3. Follow the [deployment and sign-in requirements](../README.md#deployment-and-sign-in).
   Use a preview Entra registration and register the exact Web redirect
   URI, such as `https://branch-energy.example.com/signin-oidc`. Caddy
   manages the TLS certificate for the preview hostname.

## Configure and start the preview

From the repository root on Ubuntu:

```bash
config_dir="$HOME/.config/home-energy/docker-preview"
install -d -m 0700 "$config_dir"
cp -n Docker/preview.env.example "$config_dir/preview.env"
chmod 0600 "$config_dir/preview.env"
```

Edit `preview.env` with your hostname (without a port), the shared Docker
network name (`PREVIEW_PROXY_NETWORK`), Caddy's fixed address on that
network (`PREVIEW_CADDY_IP`), Entra tenant and application IDs, and the
absolute secrets directory outside the checkout. Put only non-secret
settings in this file. Add the site block from
[Caddyfile.example](./Caddyfile.example) to the existing Caddy configuration,
replace its hostname, and reload Caddy. Keep Caddy's default handling of
`X-Forwarded-Proto` so it overwrites values supplied by the client.

Use `docker network inspect <network-name>` to confirm Caddy is attached and
to find its address on that network. Set `PREVIEW_CADDY_IP` to that address,
not the host IP or network gateway.

With the standard rootful Docker UID mapping, create the secrets directory
as `root:1654` with mode `0750`. Place these files inside as `root:1654`
with mode `0640` so the container's non-root user can read them. The directory
is mounted read-only. If Docker remaps UIDs or GIDs, use the corresponding
mapped IDs on the host.

| File                  | Contents                                                          |
|-----------------------|-------------------------------------------------------------------|
| `entra-client-secret` | Entra client secret value                                         |
| `protection.pfx`      | Separate password-protected RSA PFX for Data Protection           |
| `protection-password` | Password for `protection.pfx`                                     |

Before running setup, select a `PREVIEW_IMAGE` built from a revision that
supports trusted proxy HTTPS. Older preview images can pass the health check
but cannot sign in or accept integration keys behind Caddy. If moving from
the direct HTTPS setup, remove `PREVIEW_BIND_IP` and `PREVIEW_HTTPS_PORT`
from `preview.env` and add the Caddy settings. Keep the existing volume and
application secret files. Home Energy no longer needs the TLS files.

Run setup as the Docker operator, not with `sudo`. Enable lingering for that
account so the timer can run after logout and at boot:

```bash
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
the last promoted issue branch. Set `PREVIEW_IMAGE` to a trusted branch tag
or digest to avoid switching branches. A failed pull leaves the existing
container unchanged. A pulled image that fails startup or its health
check is reported in the journal; there is no automatic rollback.

SQLite and Data Protection keys persist in the
`home-energy-preview_preview-data` volume. Keep the protection PFX and
password when recreating the container. Follow the
[backup and restore procedure](../README.md#backup-restore-and-upgrades)
before upgrading or rolling back. Disable the timer first if restoring a
backup or taking an offline copy.

When replacing the Entra secret file at the same path, recreate the
container so it reads the new value. Use the installed Compose file for
status, recreation, or teardown:

```bash
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file preview.env ps
docker compose --env-file preview.env up -d --force-recreate --pull never --wait
```

To stop the preview without deleting its data:

```bash
systemctl --user disable --now home-energy-preview.timer
systemctl --user stop home-energy-preview.service
cd "$HOME/.config/home-energy/docker-preview"
docker compose --env-file preview.env down
```
