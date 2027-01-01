---
title: Home Energy Docker preview on Ubuntu
description: Run the Home Energy branch preview with direct HTTPS and automatic image updates.
---

Run one branch preview on an Ubuntu server using Docker Compose and a
systemd user timer. The preview serves both the UI and API directly from
Kestrel. It does not use Caddy or publish an HTTP port.

## Prepare the server

1. Install Docker Engine and the Compose v2 plugin. Use an amd64 Ubuntu
   host and an operator account that already has Docker access. Run
   `docker login ghcr.io` as that same account if the package is private.
2. Point a dedicated preview hostname at the server. Choose an IPv4
   address assigned to the server and an unused HTTPS port (default
   `18443`). Restrict access to the preview with network firewall rules
   that apply to Docker-published ports; do not rely on UFW alone.
3. Follow the [deployment and sign-in requirements](../README.md#deployment-and-sign-in).
   Use a preview Entra registration and register the exact Web redirect
   URI, such as `https://branch-energy.example.com:18443/signin-oidc`.
   Use a TLS certificate valid for the preview hostname.

## Configure and start the preview

From the repository root on Ubuntu:

```bash
config_dir="$HOME/.config/home-energy/docker-preview"
install -d -m 0700 "$config_dir"
cp -n Docker/preview.env.example "$config_dir/preview.env"
chmod 0600 "$config_dir/preview.env"
```

Edit `preview.env` with your hostname (without a port), bind address,
port, Entra tenant and application IDs, and absolute secrets directory
outside the checkout. Put only non-secret settings in this file.

With the standard rootful Docker UID mapping, create the secrets directory
as `root:1654` with mode `0750`. Place these files inside as `root:1654`
with mode `0640` so the container's non-root user can read them. The directory
is mounted read-only. If Docker remaps UIDs or GIDs, use the corresponding
mapped IDs on the host.

| File                  | Contents                                                          |
|-----------------------|-------------------------------------------------------------------|
| `tls.pem`             | PEM TLS certificate with intermediates, in leaf-to-root order     |
| `tls-key.pem`         | Unencrypted PEM private key matching `tls.pem`                    |
| `entra-client-secret` | Entra client secret value                                         |
| `protection.pfx`      | Separate password-protected RSA PFX for Data Protection           |
| `protection-password` | Password for `protection.pfx`                                     |

Run setup as the Docker operator, not with `sudo`. Enable lingering for
that account so the timer can run after logout and at boot:

```bash
bash Docker/setup.sh
sudo loginctl enable-linger "$USER"
systemctl --user status home-energy-preview.timer
```

Check `/api/health` at the public HTTPS origin with `curl`, without
disabling certificate verification. Open the same origin in your browser and
verify Entra sign-in with a preview administrator. The internal container
probe checks HTTPS on loopback only; it does not verify public certificate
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

When replacing TLS files at the same paths, recreate the container so
Kestrel loads them. Use the installed Compose file for status, recreation,
or teardown:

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
