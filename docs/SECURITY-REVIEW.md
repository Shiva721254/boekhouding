# Security review – Boekhouding

Date: 2026-12-12. Scope: `develop` at `2556a01` (after PR #13). Reviewer: Claude (AI), code reading plus automated tests. This is an internal review, **not** an independent penetration test; one should still be done before real customer data is processed (milestone F).

## Method

1. Read every HTTP route (`Http/Api.cs`), the middleware, session and MFA code (`Identity`, `Mfa`, `LoginThrottle`), file handling (`Purchases`, `Banking`, `BankCsv`, `Reporting` export), start-up (`Program.cs`) and configuration.
2. Checked dependencies: `dotnet list package --vulnerable --include-transitive` (API and tests) and `npm audit` (web): **no known vulnerabilities** on 2026-12-12.
3. For each real finding: wrote the expected behaviour in `tests/fixtures/security.expected.json` first, then the fix and a test. Each new test was checked to **fail without the fix** (mutation check).

## Findings

| # | Area | Finding | Severity | Status |
|---|---|---|---|---|
| S-1 | MFA / sessions | A session opened with the **password only** (before the user set up two-step login) became a **full session** as soon as the user enabled MFA in another session. With mandatory MFA, an attacker who knew the password could log in early, wait, and get full access once the real user enrolled. Resetting MFA (new phone) also left old sessions alive. | **High** | Fixed: enabling or resetting MFA ends all of the user's other sessions. |
| S-2 | MFA | Turning off MFA checks the password and a code but had **no attempt limit**, so a stolen session could be used to guess the password. | Medium | Fixed: wrong passwords/codes count towards the per-user MFA limit (default 10 per 15 min), recorded outside the transaction so they stick. |
| S-3 | Headers | No **Content-Security-Policy**, no **HSTS**, no Permissions-Policy. A CSP limits the damage of any future XSS bug; HSTS stops downgrade to plain HTTP. | Medium | Fixed: CSP (`script-src 'self'`, `frame-ancestors 'none'`, …), HSTS when cookies are secure (HTTPS), Permissions-Policy, Cross-Origin-Opener-Policy. A browser test checks the app still works and the browser blocks nothing. |
| S-4 | Config / secrets | Without a connection string the app silently fell back to `postgres/postgres` on localhost, in every environment. | Low | Fixed: the fallback only applies in `Development`; elsewhere start-up stops with a clear message. |
| S-5 | Reverse proxy | Behind a proxy every request seems to come from the proxy's IP, so the per-IP login limit would lock out everybody at once (and track nobody). | Medium (at deployment) | Fixed (opt-in): `ReverseProxy:KnownProxies` trusts `X-Forwarded-For/-Proto` from the listed proxy addresses only. Must be set at deployment. |
| S-6 | CSRF | The CSRF token was compared with `!=` (not constant-time). Practical risk is very low (the token is 192 random bits, per session). | Info | Fixed: `CryptographicOperations.FixedTimeEquals`. |
| S-7 | Sign-up | Anyone can create an account and a workspace (`/auth/signup`), and sign-up says when an e-mail address is already taken (lets someone check whether an address has an account). | Low / product | **Decided 2026-12-12: invitation only** (feature/invitations). |
| S-8 | Accounts | No password reset, no password change, no owner reset for a member who lost phone and recovery codes. | Low (gap) | **Decided 2026-12-12: "forgot password" added** (feature/forgot-password). Password change while logged in (PR #24) and an owner reset of a member's MFA (PR #25) followed on 2026-12-21. |

## Areas checked without findings

- **Passwords:** PBKDF2-SHA256, 210 000 iterations, 16-byte salt, constant-time compare, dummy hash for unknown addresses (no timing difference). Minimum 10 characters.
- **Sessions:** 256-bit random token in an `HttpOnly`, `SameSite=Strict`, `Secure` (outside development) cookie; only a SHA-256 hash is stored; 12-hour lifetime; logout deletes it server-side; expired sessions are cleaned up by the job runner.
- **CSRF:** every state-changing request needs the per-session `X-CSRF-Token` header, on top of `SameSite=Strict`.
- **MFA:** TOTP (RFC 6238) with replay protection, 5-minute challenge with 5 attempts, per-user and per-IP limits, recovery codes stored as hashes, secrets encrypted with Data Protection. Mandatory for everyone (D-SEC-1).
- **Tenant isolation:** every workspace route checks membership (non-members get 404, so ids cannot be probed) and runs as the restricted role `boekhouding_app` with row-level security on all tenant tables (PR #9); a test fails if a new tenant table has no policy. Role checks per action (`ctx.Require`).
- **SQL injection:** all queries use Dapper parameters; no SQL is built from user input.
- **File uploads:** receipts max 10 MB, type decided from the file's own bytes (PDF/PNG/JPEG only, not the browser's claim), file name cleaned, served as `attachment` with `nosniff`. Bank CSV max 2 MB / 5 000 rows, strict parsing, duplicate files refused. Request body max 15 MB.
- **CSV export:** cells starting with `= + - @` are prefixed, so a customer name cannot run as a spreadsheet formula.
- **Errors and logs:** problem+json without stack traces; in production no exception text is returned. Logs hold no passwords, tokens or codes.
- **CORS:** none configured, so browsers only allow the app's own origin.
- **Dependencies:** none known vulnerable (see Method).

## Still needed before real customer data (milestone F)

1. Production database login: the unrestricted paths (sign-up, invitations, seed, background jobs) write workspace rows without `app.workspace_id`; with FORCE row-level security that works for a superuser only. Production needs a separate role with `BYPASSRLS` for these paths, or they must set the workspace. **Solved 2026-12-13** in `deploy/initdb/01-roles.sh` (login role with `BYPASSRLS`, not a superuser); CI runs the suite as that role. **Tightened 2026-12-21:** the login role no longer has `BYPASSRLS`; these paths choose their workspace themselves (`Db.ScopeAsync`, `Db.ForWorkspace`, migration 017 for the invitation link), so a path that forgets to choose one sees nothing.
2. Set at deployment: HTTPS, `Session:SecureCookie=true`, `ReverseProxy:KnownProxies`, `AllowedHosts` = the real host name, `DataProtection:KeysPath` on persistent private storage, a non-superuser database login, secrets in the host's secret store.
3. An independent penetration test or security review by a person.
4. Automatic dependency alerts (GitHub Dependabot) and backups with a restore test. **Partly done 2026-12-27:** `.github/dependabot.yml` proposes updates every month as pull requests into `develop` (it works once it is on `main`). The alerts themselves are a setting for the owner: GitHub → Settings → Advanced Security → Dependabot alerts → Enable. Leave "Dependabot security updates" off: those pull requests go to `main`, not `develop`.
