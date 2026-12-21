# Deployment – STRATO VPS (Docker Compose)

Target chosen by the owner on 2026-12-13 (D-HOST-1): their STRATO VPS Linux M (2 vCPU, 4 GB RAM, 120 GB, Ubuntu 26.04, datacenter in the EU). One server runs three containers:

| Container | What | Reachable from |
|---|---|---|
| `caddy` | HTTPS (Let's Encrypt certificate, renewed automatically), HTTP → HTTPS redirect | Internet, ports 80 and 443 |
| `app` | .NET 10 API + Vue client, non-root user | Only Caddy |
| `db` | PostgreSQL 16 | Only the app (network without internet access, port never published) |

**Do not deploy real customer data before milestone F is signed off** (bookkeeper review, independent security test, privacy statement and processing agreement). Until then: synthetic data only.

## What you need

1. A domain with DNS **A records** for the domain itself (`@`) and for `www`, both pointing to the server's IPv4 address. An **AAAA record** (IPv6) is optional, but if one exists it must point to this server too. Caddy needs this to get the certificates. Production domain: **`shivaboekhouding.nl`** (bought at STRATO on 2026-12-21); see [Going live on shivaboekhouding.nl](#going-live-on-shivaboekhouding-nl).
2. SSH access to the server as `root` with an **SSH key** (`ssh-copy-id root@<server-ip>` from your own PC). When root has a key, `setup-server.sh` turns password login off; without a key it leaves passwords on and warns.
3. A plain Ubuntu server **without Plesk**: Plesk takes ports 80/443. `setup-server.sh` stops with a message if Plesk or another web server is found.
4. Optional but recommended: a free check on [healthchecks.io](https://healthchecks.io) (or similar). Put its URL in `HEALTHCHECK_URL` in `deploy/.env` and you get an e-mail when a nightly backup fails or does not run.

## First installation

```bash
ssh root@<server-ip>
curl -fsSLO https://raw.githubusercontent.com/Shiva721254/boekhouding/main/deploy/setup-server.sh
less setup-server.sh            # read it first
bash setup-server.sh
nano /opt/boekhouding/deploy/.env   # check DOMAIN, set ACME_EMAIL, SMTP_PASSWORD and MAIL_REPLY_TO
bash /opt/boekhouding/deploy/check-dns.sh       # must end with "DNS is ready"
cd /opt/boekhouding && docker compose -f deploy/compose.yaml up -d --build
docker compose -f deploy/compose.yaml ps        # all three "Up", db "healthy"
curl -fsS https://<your-domain>/api/v1/health    # {"ok":true}
```

`setup-server.sh` first checks that ports 80/443 are free (no Plesk), then installs Docker, the firewall (`ufw`: only SSH, 80, 443), automatic security updates, `fail2ban` for SSH (and checks that its jail runs), key-only SSH login when root has a key, clones the repository to `/opt/boekhouding`, writes `deploy/.env` with random passwords and installs the daily backup timer (02:30).

**Copy `BACKUP_PASSPHRASE` from `deploy/.env` into your password manager now.** Without it, backups cannot be opened.

`check-dns.sh` compares the A/AAAA records of the domain and of `www` with the server's own addresses. Start Caddy only when it passes: Let's Encrypt allows just **5 failed validations per hostname per hour**, and a domain that still points to a parking page fails every time.

## Going live on shivaboekhouding.nl

### Step 1 – DNS at STRATO (do this first: it can take up to 24 hours)

In the STRATO customer login ([STRATO FAQ: DNS-Einträge verwalten](https://www.strato.de/faq/domains/wie-kann-ich-bei-strato-meine-dns-eintraege-verwalten/)):

1. **Domains → Domainverwaltung**, click the **gear icon** next to `shivaboekhouding.nl`, open the **DNS** tab.
2. **A-Record verwalten** → choose **Eigene IP-Adresse** → enter the VPS IPv4 address → **Einstellungen übernehmen**.
3. **AAAA-Record verwalten**: if it holds an address that is not your VPS's IPv6 (for example STRATO's default webspace), switch it to the VPS IPv6 address or remove it. Let's Encrypt prefers IPv6, so a wrong AAAA record makes the certificate fail even when the A record is right.
4. **Subdomains**: create `www` if it does not exist, open it, **DNS-Verwaltung → A-Record verwalten** → the same VPS IPv4 address (and the same AAAA rule). If `www` has a **CNAME** record, remove it first: STRATO ignores A/AAAA records next to a CNAME.
5. Leave the MX records alone for now (mail for the domain is a separate choice, see step 4).

Result, for example (with `203.0.113.10` standing in for the real VPS address):

| Name | Type | Value |
|---|---|---|
| `shivaboekhouding.nl` | A | `203.0.113.10` |
| `www.shivaboekhouding.nl` | A | `203.0.113.10` |
| both | AAAA | the VPS IPv6 address, or none |

Check from your own PC (PowerShell): `Resolve-DnsName shivaboekhouding.nl` and `Resolve-DnsName www.shivaboekhouding.nl`. On the server, `check-dns.sh` does the full check.

### Step 2 – Server

1. The server must run plain Ubuntu without Plesk (`setup-server.sh` stops if `/usr/local/psa` exists). If Plesk is installed, reinstall the VPS from the STRATO panel with a plain Ubuntu image first. **This wipes the server.**
2. Make sure everything that should go live is on `main` (the server deploys `main`): release PR `develop → main` merged, CI green.
3. Run [First installation](#first-installation). `DOMAIN=shivaboekhouding.nl` is already the default in `deploy/.env.example`; set `ACME_EMAIL` to your own address. The mail settings come in step 4.

### Step 3 – Smoke test (about 10 minutes)

| Check | Expected |
|---|---|
| `curl -fsS https://shivaboekhouding.nl/api/v1/health` | `{"ok":true}` |
| `curl -sI http://shivaboekhouding.nl` | `308` redirect to `https://` |
| `curl -sI https://www.shivaboekhouding.nl` | `301` redirect to `https://shivaboekhouding.nl/` |
| Browser: padlock → certificate | Issued by Let's Encrypt, valid for `shivaboekhouding.nl` |
| `--invite-owner` link (below) | Starts with `https://shivaboekhouding.nl/#uitnodiging/` |
| First login | Asks to set up two-step login |
| `bash deploy/backup.sh` then `bash deploy/restore-test.sh` | Backup written, restore test OK |

### Step 4 – E-mail through the STRATO mailbox

Decided by the owner on 2026-12-21: the app sends from `noreply@shivaboekhouding.nl` through STRATO's SMTP server (the mailbox is included in the STRATO package). Incoming mail is forwarded to the owner's own inbox.

| Direction | Example | Where it is set |
|---|---|---|
| App → user (forgot password) | From `noreply@shivaboekhouding.nl`, via `smtp.strato.de:465` (SSL/TLS) | STRATO mailbox + `deploy/.env` |
| Replies to those mails | `Reply-To: <your inbox>+boekhouding@…` | `MAIL_REPLY_TO` in `deploy/.env` |
| People → you | `info@shivaboekhouding.nl` forwards to `<your inbox>+boekhouding@…` | STRATO forwarder |

In the STRATO customer login:

1. **E-Mail → Verwaltung**: create the mailbox `noreply@shivaboekhouding.nl` with a long random password (password manager).
2. Create `info@shivaboekhouding.nl` as a **forwarder** (Weiterleitung) to your own inbox. With Gmail, a `+tag` such as `you+boekhouding@gmail.com` still arrives in your inbox and can be filtered on.
3. **Domainverwaltung → gear icon → DNS**: leave the **MX records** on STRATO (that is where `noreply@` and `info@` live; changing the A record does not touch MX). DKIM and DMARC are on by default at STRATO ([DKIM](https://www.strato.de/faq/mail/wie-kann-ich-fuer-meine-domain-die-dkim-einstellungen-aendern/), [DMARC](https://www.strato.de/faq/hosting/dmarc-bei-strato-aktivieren/)); leave them on.

On the server, in `deploy/.env` (`MAIL_FROM`, `SMTP_HOST=smtp.strato.de`, `SMTP_PORT=465` and `SMTP_USER` are already filled in from `.env.example`):

```bash
SMTP_PASSWORD=<the noreply mailbox password>
MAIL_REPLY_TO=you+boekhouding@gmail.com
```

STRATO only accepts a From address that belongs to the mailbox you log in with, so `MAIL_FROM` and `SMTP_USER` must use the same address. Restart the app (`docker compose -f deploy/compose.yaml up -d`), then test: use "Wachtwoord vergeten" for your own account, and in Gmail open the mail → ⋮ → **Show original**. `SPF`, `DKIM` and `DMARC` should all say `PASS`; if SPF does not, set STRATO's SPF rule for the domain in the DNS tab. Errors are logged without the mail content: `docker compose -f deploy/compose.yaml logs app | grep -i "e-mail"`.

### Step 5 – Owner decisions before real data

- **Off-site backup** target (`OFFSITE_TARGET`) and **backup alerts** (`HEALTHCHECK_URL`).
- **Milestone F** sign-off (bookkeeper review, security test, privacy statement, processing agreement) before any real customer data. Until then: synthetic data only.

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
- `www` redirect and `check-dns.sh` checked in the build sandbox on 2026-12-21 (`caddy adapt` gives one route per host; `check-dns.sh` passes for a name that resolves to the machine and fails, with the record to fix, for one that does not).
- `Mail:ReplyTo` covered by `MailTests` (header present when set, absent when empty).
- **Not yet done on the real server:** `setup-server.sh`, a real Let's Encrypt certificate for `shivaboekhouding.nl`, mail through STRATO SMTP, off-site backup.
