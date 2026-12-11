# Deployment and operations

`VERSION` is the canonical Ludarium application release identity. Deployment examples derive the image tag and candidate path from that file so operator documentation cannot silently lag behind the executable release.

## Production topology

The primary Unraid profile runs the ASP.NET Core application and its private PostgreSQL 16 process in one supervised `Ludarium` container. PostgreSQL has no host port. Source game libraries are separate bind mounts and must stay `:ro`; app data, cache, exports and PostgreSQL data are the only writable locations.

The production container is expected to have a read-only root filesystem, `CapDrop=ALL`, only the documented PostgreSQL/bootstrap capability additions, `no-new-privileges`, no Docker socket, no privileged mode and no host networking. The deploy workflow verifies these properties again after promotion.

## Runtime supervision

`ludarium-entrypoint.sh` supervises PostgreSQL and the API inside the one container:

- **Configuration first.** Before PostgreSQL starts, the entrypoint runs `Ludarium.Api.dll --validate-config` (the same connection-string and administrator-token checks the API runs at startup, without any database access). A rejected configuration exits with code `78` and the message "Ludarium configuration is invalid ... PostgreSQL was not started"; fix `deploy.env`/`.env` and redeploy instead of waiting for a crash loop.
- **Database exposure.** PostgreSQL is started with `listen_addresses=127.0.0.1`, and `pg_hba.conf` is rewritten on every start to allow only the local socket and `127.0.0.1`/`::1`. The authentication methods already used for the socket and loopback are preserved, so the API login and `docker exec Ludarium pg_dump` keep working; the inherited `host all all all scram-sha-256` rule from older data directories is removed. Sibling containers cannot reach the database.
- **Shared-host sizing.** PostgreSQL runs with `max_connections=64`, `shared_buffers=256MB`, `work_mem=8MB`, `log_min_duration_statement=1000` and `log_autovacuum_min_duration=1000`. The API pool uses at most 32 connections.
- **Shutdown order.** On `docker stop` the API receives SIGTERM and gets up to 25 seconds; PostgreSQL then receives a fast shutdown (SIGINT) and gets up to 30 seconds, followed by an immediate shutdown and only then SIGKILL. A clean stop logs `database system is shut down`, and the next start must not report `not properly shut down`. Compose sets `stop_grace_period: 90s` and the Unraid templates pass `--stop-timeout=90`; do not lower them.
- **Resource limits.** Compose limits Ludarium to `mem_limit: 3g` (steady state is about 220 MiB), `cpus: 2`, `pids_limit: 512` and `shm_size: 256m`, with rotated `json-file` logs (10 MB x 5). The Unraid templates carry the same limits in `ExtraParams`.
- **Health.** The image health check calls `/health/ready` every 30 seconds with a 10-second timeout, a 300-second start period and a 5-second start interval. Readiness requires a reachable database, a compatible schema and a writable `/app/data`. A schema is compatible when it lies between `PostgresStore.MinimumCompatibleSchemaVersion` and `CurrentSchemaVersion`, or when the newer release that migrated it recorded this release as compatible; a rollback after a purely additive migration therefore becomes healthy, while one after a breaking migration stays unready.
- **Logs.** JSON console lines carry a UTC `Timestamp`. Successful routine polls (`/health/*`, `GET /api/v1/system/status`, `/system/playability`, `/scans`, `/jobs`) are logged at Debug; failures stay at Information.
- **Switch sidecar.** With `compose.switch.yml`, Ludarium waits only for the sidecar to start (`service_started`). Switch play is optional and fails closed when the sidecar is unhealthy.

## DockerMan icon

Copy `deploy/unraid/Ludarium-icon.png` to `/boot/config/plugins/dockerMan/images/Ludarium-icon.png` on the Unraid host. Both XML templates and the `net.unraid.docker.icon` labels of the Ludarium, Switch and Dolphin containers reference that path. For an existing container, enable Advanced View in DockerMan, set Icon URL to the same path, apply and refresh the Docker page. Installing the icon does not require rebuilding an image.

## Clean start

1. Copy `deploy/.env.example` to an operator-owned, untracked `deploy/.env`.
2. Replace `POSTGRES_PASSWORD` and `LUDARIUM_ADMIN_TOKEN` with independent high-entropy values. Production rejects placeholder/short administrator tokens.
3. Set `GAMES_LIBRARY`, `PS4_LIBRARY` and `PS5_LIBRARY` to existing directories on the Docker host. Compose mounts each one read-only and refuses to create a directory at a mistyped path. For an unused slot, explicitly choose an existing empty directory.
4. Set `PUID`/`PGID` to a numeric identity that may read the libraries and own Ludarium appdata.
5. Set `LUDARIUM_DATA_ROOT` to an absolute directory **outside** the source checkout (for example `/mnt/user/appdata/ludarium/data`) and check it with `sh deploy/verify-data-root.sh "$LUDARIUM_DATA_ROOT"`. Ludarium refuses to start on the checkout's own `deploy/data` (ADR 0085).
6. From `deploy/`, build and start the stack:

```sh
release="$(tr -d '\r\n' < ../VERSION)"
export LUDARIUM_RELEASE_VERSION="$release"
export LUDARIUM_IMAGE="ludarium/ludarium:$release"
docker compose build --pull
docker compose up -d --wait
```

Wait for `/health/ready` and Docker health to become healthy before starting any scan. Add `/library/games`, `/library/ps4` and `/library/ps5` in Settings and verify every source. A writable or unverifiable source remains fail-closed.

## Browser play and capacity

Browser play is explicit operator action only. The browser never supplies a source path: Ludarium resolves the scan-derived artifact server-side, revalidates current presence/read-only evidence and authorizes only release-qualified platform/container mappings.

`BROWSERPLAY_MAX_SESSIONS` is bounded from 1 through 8 and defaults to 2. Admission is serialized transactionally in PostgreSQL, so concurrent start requests cannot oversubscribe the configured capacity. Candidate ambiguity is evaluated over the complete linked artifact set before the query result is bounded; multiple M3U/CUE/playable candidates therefore fail closed instead of being hidden by pagination.

## Native remote players

Optional Switch and Dolphin profiles remain isolated sidecars with their own read-only game mounts, server-side credentials, certificate-pinned proxying and separately authenticated exact-title control channels. Player session capabilities remain HttpOnly/Strict at the proxy boundary.

Native player session descriptors and **SHA-256 token hashes only** are persisted under:

```text
/app/data/native-player-sessions
```

The plaintext capability token is never persisted. This allows a valid native-player authorization/revocation boundary to survive an API container restart instead of losing state while a sidecar may still be running. The path can be overridden with `LUDARIUM_NATIVE_SESSION_STATE_ROOT`, but it must remain app-owned and must never point into a source library.

### Switch

Combine `compose.yml` and `compose.switch.yml` after configuring the required `SWITCH_*` secrets, certificate pin, appdata path and existing read-only game source. The overlay also needs the external `ludarium-sidecars` network. For an installation using only Eden, create it once with `docker network create ludarium-sidecars` if it does not yet exist. Operator-owned production keys stay in the firmware/key vault and are provisioned only into app-owned sidecar state.

```sh
docker compose -f compose.yml -f compose.switch.yml up -d
```

### GameCube/Wii (Dolphin)

Configure isolated Dolphin appdata, both read-only source roots, independent remote credentials/control token, TLS certificate pin and a deterministic qualified fixture digest before enabling exact-title play.

```sh
LUDARIUM_DEPLOY_ENV="$PWD/.env" sh sidecars-up.sh
```

Run this from `deploy/` after building the sidecar image and setting `SIDECAR_PROFILES` in the environment file. Include `dolphin` and every existing profile you intend to keep running. Switch 2 uses `switch2` in the same list. The helper reconciles the whole sidecar project and creates its shared network. The main application reads player settings from `compose.switch.yml`. Set `DOLPHIN_FIXTURE_SHA256` to the exact fixture digest produced by the live launch and savestate gate.

## Reverse proxy and rate limiting

Expose Ludarium outside a trusted LAN only through HTTPS. Do not log `Authorization`. The proxy may retain `X-Forwarded-For` for its own trusted observability, but Ludarium deliberately does **not** use forwarded client addresses as the rate-limit identity in the current single-administrator model. The directly connected peer owns one deployment-wide read/mutation/expensive-operation budget.

Do not enable unrestricted ASP.NET forwarded-header trust merely to obtain per-client quotas. If a future multi-user mode needs forwarded client identity, configure exact trusted `KnownProxies`/`KnownIPNetworks` first and then introduce that behavior with dedicated tests.

The main SPA additionally ships a Content Security Policy and `no-referrer` policy. Dedicated emulator/player pages retain their stricter cross-origin isolation and scoped content policies.

## Managed validation

For source/runtime changes, run the managed validation profile. The full profile includes locked .NET restore/build/tests, frontend clean install/tests/build/audit, controller tests, exact candidate image build, current-tree secret scanning, **complete Git-history** secret scanning, CycloneDX SBOM and Grype with a High/Critical fail threshold.

The security profile refuses a shallow Git worktree. Gitea release jobs therefore checkout complete history. Documentation-only PRs may use the bounded source fast path; production promotion never skips exact-revision full validation.

## Isolated Unraid candidate

Never point a candidate at production appdata. Derive its identity from `VERSION`:

```sh
release="$(tr -d '\r\n' < ../VERSION)"
export LUDARIUM_CANDIDATE_DATA_ROOT="/mnt/user/appdata/ludarium-candidate/$release"
export LUDARIUM_CANDIDATE_PORT=1232
export LUDARIUM_IMAGE="ludarium/ludarium:$release"
export LUDARIUM_RELEASE_VERSION="$release"
./run-candidate-gate.sh
```

The candidate gate must verify isolated appdata/network/container identity, schema/readiness, source mounts `RW=false`, source manifests, restart behavior, database backup/restore, frontend browser/accessibility workflows and the security gates. Never reuse a partially interrupted candidate root as final release evidence.

## Production promotion

Production promotion uses the protected Gitea `main` branch and its deployment controller after the candidate revision passes full validation. The promotion requires the following evidence:

1. verifies repository/SHA and deploy-runner contract;
2. refuses promotion if `gitea-deploy-control` or the production database is unavailable;
3. creates and verifies a mode-600 custom-format PostgreSQL backup;
4. deploys the exact requested Gitea revision;
5. verifies OCI revision/version labels and exact release tag;
6. verifies Docker health, restart count, read-only root, capability policy and `no-new-privileges`;
7. verifies all three game-library destinations remain `RW=false`.

A failed prerequisite is a failed promotion, never permission to bypass the gate.

## Backup and rollback

Scheduled backups (ADR 0078): the app writes a verified custom-format `pg_dump` of the catalog to `/app/backups` (`LUDARIUM_BACKUP_PATH`), daily by default, and keeps the newest seven. Settings → Backups changes the schedule and retention and starts a backup on demand. Each file is `ludarium-<UTC>.dump`, mode 600, with a `.sha256` sidecar, and is accepted only after `pg_restore --list` reads it. Pruning never touches files with other names, so operator dumps can share the directory.

The Compose file mounts `${LUDARIUM_BACKUP_ROOT:-${LUDARIUM_DATA_ROOT}/backups}`. That default lives on the same pool as the database. Point `LUDARIUM_BACKUP_ROOT` at another disk or pool, or copy the directory off the server on a schedule (for example with the Unraid User Scripts plugin or `rclone`); a backup on the same disk does not survive that disk. Restore with `pg_restore --clean --if-exists -d ludarium <file>` after stopping the app.

Before any manual maintenance window, create a custom-format PostgreSQL dump and retain the exact previous image digest. A rollback requires the matching prior application image **and** its matching pre-upgrade database dump; do not run an older application against a newer schema unless a compatibility statement explicitly permits it. The readiness check enforces that statement: releases record their `MinimumCompatibleSchemaVersion` in the database, and an older release reports ready only when that value permits it.

Game libraries are not part of the database/appdata backup and must remain untouched. Candidate cleanup is deliberately separate from production cleanup and must never target `/mnt/user/appdata`, `/mnt/user/appdata/ludarium` or any configured library root.
