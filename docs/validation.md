# Documentation validation

Documentation checks cover navigation, links, schema consistency and diagram syntax. Application security requires the separate tests listed in [operations and testing](operations-and-testing.md).

## Validation checklist

| Check | Scope |
| --- | --- |
| Site build | Build all documentation pages with MkDocs strict mode |
| Navigation | Include every page and display UC-01 through UC-07 in the use-case sidebar labels |
| Diagrams | Parse all nine Mermaid diagrams: seven sequences, one architecture diagram and one entity-relationship diagram |
| Links | Check local page/file targets and section anchors in the generated site |
| Schema | Regenerate schema.sql from EF migrations and compare its PostgreSQL schema with a freshly migrated database |
| Acceptance coverage | Check 24 unique Sprint 1 case IDs, eight deferred account-management case IDs and 16 phase 2 case IDs |
| Formatting | Run `git diff --check` |

## Local setup

Run from the repository root:

```bash
python3 -m venv .venv
.venv/bin/pip install mkdocs-material
.venv/bin/mkdocs build --strict
.venv/bin/mkdocs serve
```

Use the virtual environment's executable so MkDocs loads Material and `pymdown-extensions` from the same installation. The latter provides `pymdownx.superfences`.

## Diagram checks

MkDocs preserves Mermaid source blocks for the browser to render. A successful site build therefore does not establish that diagram syntax is valid. Validate the source with Mermaid 11 and inspect diagrams in the served site.

Use commas or separate messages inside sequence labels. Mermaid treats a literal semicolon as a statement separator; a displayed semicolon must use `#59;`. See the [Mermaid sequence syntax reference](https://mermaid.js.org/syntax/sequenceDiagram.html#entity-codes-to-escape-characters).

## Application verification

On 18 September 2026, the SQL generated through
`20260917091807_AddSessionsAndLoginLockout` was applied to an empty PostgreSQL 18
database and compared with a second database initialized using `dotnet ef database
update`. Schema-only dumps (excluding PostgreSQL dump guard tokens) and both EF
migration-history rows matched. EF reported no pending model changes, and the
strict MkDocs build passed. The disposable databases were removed afterward.

This verifies the current SQL artifact, not association isolation or a complete
application acceptance run. Record broader results in [traceability](traceability.md),
including authorization, MFA/OIDC, encryption and backup restoration. Documentation
validation does not establish production readiness.


## Local #78 verification — 20 September 2026

The local container implementation passes a clean-checkout CI-style OpenSSL-CA
HTTPS smoke run (on an independent network/ports), the .NET Release build with warnings as
errors and all 59 tests. The real nginx HTTPS smoke suite passes with certificate
chain/hostname verification against the local CA: HTTP redirects, SPA deep links,
secure cookie attributes, CSRF denial, restricted seeded login, logout/replay,
forwarding-header rejection, rate limiting and runtime privilege checks. Stopping PostgreSQL makes `/health/ready` return 503. Recreating
backend/frontend preserves CSRF validation and nginx resolves the replacement
upstreams. An existing-volume probe restores legacy bootstrap ownership and removes
the runtime role, then verifies normal provisioning/startup preserves credential
rows and passwords while transferring ownership and restoring limited grants.

Browser/system trust installation still needs the developer's OS credentials;
explicit CA verification by the smoke client does not establish browser trust.
The full UI is still a mock, association authorization and real password change
remain unimplemented, and no public VM deployment or PostgreSQL 16 data conversion
is claimed. See the [runbook](local-https.md) for repeatable commands and the
[backlog](internship-backlog.md#proposed-78-description-update-after-local-container-implementation)
for proposed task wording and closure gates.

## Backup restore & session invalidation drill (#119) — 8 December 2026

Executed against repository commit `4c23864` (including Migration 3
`20260923120000_AddUserActiveState`, `#89`) on an isolated Docker Compose stack
(`postgres:18-alpine`, `nginx:1.28-alpine`, built `backend` and `frontend`
images, disposable OpenSSL CA, `SeedDemoData__Enabled=true`).

### Reproducible procedure

1. Start an isolated stack (`docker compose -p locatarius-drill-119 up --build --wait`)
   and authenticate the seeded administrator over HTTPS, complete forced
   first-login password change, create a synthetic resident (`POST /api/residents`),
   complete the resident's first-login password change, and report a synthetic
   issue (`POST /api/issues`). Confirm both session cookies return `200` on
   `GET /api/auth/me`.
2. Capture a timed logical backup with `pg_dump -U locatarius_admin -d locatarius_db`
   into a temporary outside-repo dump file.
3. Launch a separate empty disposable `postgres:18-alpine` container on the same
   Docker network, run `docker/postgres/provision.sql`, run a timed restore via
   `psql -v ON_ERROR_STOP=1 -U locatarius_admin -d locatarius_db`, and re-apply
   `docker/postgres/grants.sql`.
4. Execute `DELETE FROM sessions;` on the restored disposable PostgreSQL 18
   container (incident containment / session invalidation step).
5. Stop the original `postgres` and `backend` containers, start a disposable
   `backend` container connected to the restored PostgreSQL 18 container as
   `locatarius_app` (reusing the persisted `dataprotection` volume), and verify
   pre-backup cookie replay, fresh authentication, restored business records,
   RBAC enforcement, and runtime DB least privilege through nginx HTTPS.
6. Tear down all disposable containers, volumes, networks, temporary certificates,
   and delete the temporary SQL dump file.

### Observed measurements and results

- **Database engine:** `PostgreSQL 18.6 on x86_64-pc-linux-musl, compiled by gcc (Alpine 15.2.0) 15.2.0, 64-bit`
- **Backup timestamp (UTC):** `2026-12-08T08:16:05Z`
- **Dump duration & size:** `0.346 s` (`24,860` bytes logical SQL dump)
- **Disposable restore duration:** `0.373 s` (`0` errors with `ON_ERROR_STOP=1`)
- **Session invalidation (`DELETE FROM sessions;`):** `DELETE 2` in `0.106 s`
- **Combined measured dump + restore + invalidation time:** `0.825 s`

| Table | Pre-backup | Post-restore (before wipe) | Post-wipe (`DELETE FROM sessions;`) |
| --- | ---: | ---: | ---: |
| `users` | `9` | `9` | `9` |
| `buildings` | `2` | `2` | `2` |
| `apartments` | `7` | `7` | `7` |
| `issues` | `4` | `4` | `4` |
| `sessions` | `2` | `2` | `0` |

- **Stolen / pre-backup session replay checks (all passed):**
  - Pre-backup admin cookie -> `GET /api/auth/me` -> `401 UNAUTHENTICATED`
  - Pre-backup admin cookie -> `GET /api/residents` -> `401 UNAUTHENTICATED`
  - Pre-backup resident cookie -> `GET /api/auth/me` -> `401 UNAUTHENTICATED`
  - Pre-backup resident cookie -> `GET /api/issues` -> `401 UNAUTHENTICATED`
- **Data survival, RBAC & DB least-privilege checks (all passed):**
  - Fresh admin login with post-change password -> `200` (`next: "app"`);
    `GET /api/residents` returned `8` residents including the pre-backup drill
    resident, `GET /api/apartments` returned `7` apartments, and
    `GET /api/issues` returned `4` issues including the pre-backup drill issue.
  - Fresh resident login with post-change password -> `200` (`next: "app"`);
    `GET /api/issues` returned the restored drill issue, and
    `GET /api/residents` returned `403 FORBIDDEN`.
  - Live SQL check as `locatarius_app` on the restored container confirmed DML
    on `sessions` with no `public` schema `CREATE` privilege and no `SELECT`
    privilege on `"__EFMigrationsHistory"`.
- **Cleanup & limitations:** All temporary containers, volumes, networks,
  certificates, and the SQL dump were deleted immediately after verification.
  This rehearsal validates local logical backup/restore and session revocation
  on PostgreSQL 18; encrypted offsite backup storage (e.g. `age` / external KMS
  key custody), host volume encryption, and automated nightly scheduling remain
  production deployment requirements.

## Automated test verification (#119) — 8 December 2026

Verified against commit `4c23864` (`.NET 10.0` SDK and `Node 22` containers):

| Suite | Command | Observed result |
| --- | --- | --- |
| Backend Release build | `dotnet build backend/Locatarius.slnx --configuration Release --warnaserror` | Succeeded (`0` warnings, `0` errors) |
| Backend unit, HTTP & PostgreSQL 18 integration tests | `dotnet test backend/Locatarius.slnx --configuration Release --no-build` | **276 passed, 0 failed, 0 skipped** (`43 s`, including Testcontainers `postgres:18-alpine`) |
| Frontend Vitest unit & component tests | `npm --prefix frontend test -- --run` | **8 test files passed, 81 tests passed** (`auth.test.ts` 16, `issues.test.ts` 17, `residents.test.ts` 3, `ReportIssuePage.test.tsx` 3, `IssueTriage.test.tsx` 4, `App.test.tsx` 20, `Residents.test.tsx` 7, `ResidentFormDialog.test.tsx` 11) |
| Frontend lint & production build | `npm --prefix frontend run lint && npm --prefix frontend run build` | ESLint `0` errors; `tsc -b && vite build` succeeded (`50` modules) |
| Documentation build | `mkdocs build --strict` | Passed with `0` warnings/errors |
