# Deployment – STRATO VPS (Docker Compose)

Target chosen by the owner on 2026-12-13 (D-HOST-1): their STRATO VPS Linux M (2 vCPU, 4 GB RAM, 120 GB, Ubuntu 26.04, datacenter in the EU). One server runs three containers:

| Container | What | Reachable from |
|---|---|---|
| `caddy` | HTTPS (Let's Encrypt certificate, renewed automatically), HTTP → HTTPS redirect | Internet, ports 80 and 443 |
| `app` | .NET 10 API + Vue client, non-root user | Only Caddy |
| `db` | PostgreSQL 16 | Only the app (network without internet access, port never published) |

**Do not deploy real customer data before milestone F is signed off** (bookkeeper review, independent security test, privacy statement and processing agreement). Until then: synthetic data only.

## What you need

1. A domain or subdomain (for example `boekhouding.<your-domain>.nl`) with a DNS **A record** pointing to the server's IPv4 address (and an **AAAA record** for IPv6, optional). Caddy needs this to get the certificate.
2. SSH access to the server as `root` with an **SSH key** (`ssh-copy-id root@<server-ip>` from your own PC). When root has a key, `setup-server.sh` turns password login off; without a key it leaves passwords on and warns.
3. A plain Ubuntu server **without Plesk**: Plesk takes ports 80/443. `setup-server.sh` stops with a message if Plesk or another web server is found.
4. Optional but recommended: a free check on [healthchecks.io](https://healthchecks.io) (or similar). Put its URL in `HEALTHCHECK_URL` in `deploy/.env` and you get an e-mail when a nightly backup fails or does not run.

## First installation

```bash
ssh root@<server-ip>
curl -fsSLO https://raw.githubusercontent.com/Shiva721254/boekhouding/main/deploy/setup-server.sh
less setup-server.sh            # read it first
bash setup-server.sh
nano /opt/boekhouding/deploy/.env   # set DOMAIN, ACME_EMAIL (and SMTP_* when you have a mail provider)
cd /opt/boekhouding && docker compose -f deploy/compose.yaml up -d --build
docker compose -f deploy/compose.yaml ps        # all three "Up", db "healthy"
curl -fsS https://<your-domain>/api/v1/health    # {"ok":true}
```

`setup-server.sh` first checks that ports 80/443 are free (no Plesk), then installs Docker, the firewall (`ufw`: only SSH, 80, 443), automatic security updates, `fail2ban` for SSH (and checks that its jail runs), key-only SSH login when root has a key, clones the repository to `/opt/boekhouding`, writes `deploy/.env` with random passwords and installs the daily backup timer (02:30).

**Copy `BACKUP_PASSPHRASE` from `deploy/.env` into your password manager now.** Without it, backups cannot be opened.

## First owner account

Sign-up is by invitation only. Create the link on the server and open it in your browser:

```bash
cd /opt/boekhouding
docker compose -f deploy/compose.yaml exec app dotnet Boekhouding.Api.dll --invite-owner you@example.nl
```

After accepting, the app asks you to set up two-step login (required for everyone).

## Updating to a new version

```bash
bash /opt/boekhouding/deploy/update.sh
```

`update.sh` takes a backup, pulls the new code, downloads the newest base images (`postgres:16`, `caddy:2`, `dotnet/aspnet:10.0`) and rebuilds the app with `--pull`, then restarts what changed. Database migrations run automatically when the app starts; Caddy waits until the app's health check passes.

**Run it at least once a month, even without a new app version.** Ubuntu's automatic updates patch the server itself, but not the software inside the containers: only a fresh image pull brings those security fixes. A plain `docker compose up -d --build` reuses the old cached images.

## Backups and restore

- `deploy/backup.sh` (daily via `boekhouding-backup.timer`): `pg_dump` of the database plus the Data Protection keys, both encrypted with AES-256 (`gpg`), 14 days kept in `deploy/backups/`.
- **Off-site copy:** a backup on the same server is lost with the server. Set `OFFSITE_TARGET` in `deploy/.env` to an rsync/SSH target (for example STRATO HiDrive) — owner decision, not set up yet. The server only adds files there and never deletes them, so wiping the server's backups cannot wipe the off-site copies; clean up old files on the target with its own retention or snapshots.
- **Alerts:** with `HEALTHCHECK_URL` set, every backup pings that URL (or `URL/fail` on an error). A failed or missing backup then reaches your inbox instead of only the server's journal (`journalctl -u boekhouding-backup`).
- Container logs are capped at 5 × 10 MB per container (`x-logging` in `compose.yaml`), so they cannot fill the disk.
- `deploy/restore-test.sh`: restores the newest backup into a temporary database next to the live one and compares row counts. Run it monthly, and after every change to the backup setup.
- Full restore after a disaster: install a new server with `setup-server.sh`, copy `deploy/.env` and the backups back, start only `db`, restore with `pg_restore`, restore the keys into the `keys` volume, then start everything.

## Firewall and Docker

Docker writes its own firewall rules, so any port listed under `ports:` in `compose.yaml` is open to the internet even when `ufw status` says otherwise. Only Caddy publishes ports (80, 443). **Never add `ports:` to the `db` service**; to look at the database, use `docker compose -f deploy/compose.yaml exec db psql -U postgres boekhouding`.

## Database roles (why the app is not a superuser)

`deploy/initdb/01-roles.sh` creates, on the first start of the database volume:

- `boekhouding_app` – no login; every workspace request switches to it, and row-level security limits it to one workspace.
- `boekhouding` – the app's login: **not** a superuser, owns the database, member of `boekhouding_app`, and has **no** `BYPASSRLS`: row-level security applies to it as well. Until the code chooses a workspace it sees no workspace rows, so a forgotten workspace filter fails closed. Sign-up, invitations, the seed and background jobs choose the workspace they work on themselves; workspace requests switch to `boekhouding_app`. Backups run as `postgres`, because `pg_dump` must see every workspace.

A database created before 2026-12-21 still has `BYPASSRLS` on this role. Remove it once, after updating the app: `docker compose -f deploy/compose.yaml exec db psql -U postgres -c "alter role boekhouding nobypassrls"`.

CI runs the whole test suite a second time as such a role.

## Checked so far

- The full stack (`compose.yaml` with Caddy on `localhost`) ran in a test container on 2026-12-13: health 200 over HTTPS, HTTP → HTTPS redirect, security headers and HSTS present, `--invite-owner` → accept → login, open sign-up refused (403), MFA setup works and its key survives an app restart, backup + restore test OK.
- In that test the app image was built from locally published files, because the build sandbox cannot reach NuGet from inside Docker; CI builds the real `Dockerfile`.
- **Not yet done on the real server:** `setup-server.sh`, a real Let's Encrypt certificate, SMTP mail, off-site backup.
