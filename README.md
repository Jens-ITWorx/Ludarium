# Ludarium

**Turn your own game files into a library you can search, organise and verify.**

Ludarium is a local-first catalog for ROMs, disc images and archived Windows
installers. It reads your source folders, connects related files and shows
the evidence behind each match. Run it on Unraid or another Docker host.

[Interface](#explore-the-interface) · [Features](#what-you-can-do) · [Quick start](#quick-start) · [Architecture](#architecture) · [Development](#development) · [Documentation](docs/README.md)

![Ludarium home showing recently added titles, platform groups, and archive review priorities](docs/screenshots/home-desktop.png)

## Explore the interface

These screenshots were captured from **Ludarium 0.4.47-rc.1** using a fictional archive. The demo uses placeholder artwork and synthetic scan results.

### Browse your library

Find a title, narrow the list by platform, and open the record to inspect its versions and supporting files.

![Ludarium library with search filters and fictional game covers](docs/screenshots/library-desktop.png)

<details>
<summary>See the library on a phone</summary>

<img src="docs/screenshots/library-mobile.png" width="390" alt="Ludarium mobile library with compact filters and a two-column cover grid">

</details>

### Review uncertain matches

Use **Attention** to review incomplete bundles and other findings with the scan evidence beside each decision.

![Ludarium attention view showing a synthetic incomplete bundle](docs/screenshots/attention-desktop.png)

## What you can do

- discover and fingerprint files without renaming, moving or executing them;
- group multi-file games, discs, installers, patches and DLC into useful catalog entries;
- review uncertain matches instead of silently accepting guesses;
- find duplicates and integrity problems while retaining the evidence behind each result;
- organise games with collections, tags, favourites, play status, ratings and notes;
- enrich metadata from optional providers while keeping manual values authoritative;
- export JSON, EmulationStation and Pegasus-compatible catalog data;
- keep emulator saves and savestates as bounded, immutable revisions in the Game Data Vault;
- optionally launch supported browser or isolated native players.

The source libraries are mounted read-only. Ludarium writes only to its own PostgreSQL database,
cache, exports and explicitly configured player data. Scanned native files are never executed by the
cataloging pipeline.

## Quick start

You need Docker with Compose, three existing source directories and a separate writable directory for
Ludarium's data. Use two independent random secrets of at least 32 characters.

```sh
cp deploy/.env.example deploy/.env
# In deploy/.env set POSTGRES_PASSWORD, LUDARIUM_ADMIN_TOKEN and LUDARIUM_DATA_ROOT.
# Set GAMES_LIBRARY, PS4_LIBRARY and PS5_LIBRARY to existing directories on the Docker host.
docker compose --env-file deploy/.env -f deploy/compose.yml up -d --build --wait
```

Open `http://localhost:1230` and sign in with the administrator token. In **Settings → Libraries**,
choose **Add library** and enter a container path such as `/library/games`. The other two mounts appear
at `/library/ps4` and `/library/ps5`. Verify the source, then open **Activity → Scans** and start a
Quick scan. Games appear in **Library** as the catalog fills. You can set a password in Settings for
future visits. The readiness endpoint is `/health/ready`.

Before scanning, confirm in the container details that every `/library/*` mount is read-only. The
application refuses unsafe paths and does not need write access to your originals. See
[`deploy/README.md`](deploy/README.md) for Unraid templates, backups, upgrades, optional providers and
isolated player sidecars.

## How the workflow feels

1. Add one or more library roots and run a quick inventory.
2. Open the review queue for unknown files, ambiguous matches and incomplete bundles.
3. Accept or correct proposed identities; Ludarium preserves the evidence and confidence behind them.
4. Browse the resulting catalog, build collections and inspect integrity or duplicate reports.
5. Run deeper hashes or exports only when useful; the original files remain untouched throughout.

Ludarium is an archive manager, not a downloader, storefront or rights-management bypass. It does not
ship games, firmware, console keys, provider datasets or third-party credentials. You are responsible
for the content you index and for complying with the rules that apply to it.

## Security and privacy

- Keep Ludarium on a trusted network or place it behind an authenticated HTTPS reverse proxy.
- Use a unique admin token; production startup rejects missing, short and obvious placeholder tokens.
- Treat the browser-player origin as privileged. A distinct player origin is recommended when exposing
  browser emulation beyond a trusted LAN.
- Optional metadata providers receive only the requests required for enrichment and are disabled when
  no credentials are configured.
- Report vulnerabilities privately using [`SECURITY.md`](SECURITY.md).

## Architecture

```mermaid
flowchart LR
    Libraries[Read-only archive mounts] --> Scanner[Inventory and fingerprints]
    Scanner --> Review[Explicit review queue]
    Review --> Catalog[(PostgreSQL catalog)]
    Catalog --> Web[React library and collections]
    Catalog --> Exports[Portable catalog exports]
```

The cataloging pipeline only reads mounted source libraries. PostgreSQL stores identities, provenance, collections and review state; cache, exports and optional player data use separate writable locations. This separation lets you re-scan or restore the catalog without changing original game files.

## When an archive appears empty

Check the container's read-only library mounts and file permissions, then inspect scan progress and the reported format confidence. A mounted directory can be accessible without containing a recognized game format. Review uncertain candidates before correcting metadata or resolving duplicate groups.

Preserve manual decisions and application state during upgrades. Keep a backup of the catalog in addition to the original archive: rescanning source files does not recreate your notes, collections and review decisions. Exporting a launcher catalog does not grant rights to redistribute its games or binaries.

## Development

The backend targets .NET 10 (ASP.NET Core, PostgreSQL), the interface uses React 19, TypeScript and
Vite, and the emulator sidecar controllers use Python's standard library.

```text
src/
  Ludarium.Domain/          entities and invariants, no dependencies
  Ludarium.Application/     use cases, policies and ports
  Ludarium.Infrastructure/  PostgreSQL store, file system, analyzers, metadata providers
  Ludarium.Api/             REST API, live progress stream, durable background jobs, hosts the web app
  Ludarium.HealthCheck/     container health probe
  Ludarium.Web/             React interface
tests/                      unit, integration, architecture, controller and end-to-end tests
fixtures/                   synthetic libraries and catalogs used by the tests
deploy/                     Compose files, Unraid templates, sidecars and release gates
docs/                       design reference, decision records and safety invariants
```

Common commands:

```sh
dotnet build Ludarium.slnx
dotnet test tests/Ludarium.UnitTests
dotnet test tests/Ludarium.IntegrationTests      # needs Docker for PostgreSQL Testcontainers
cd src/Ludarium.Web && npm ci && npm test
```

The complete source-only validation runs without Docker privileges:

```sh
sh deploy/run-managed-validation.sh source
```

Image, runtime and release gates live in `deploy/` and are described in
[`deploy/README.md`](deploy/README.md) and [`deploy/PROJECT_RELEASE.md`](deploy/PROJECT_RELEASE.md).
Read [`CONTRIBUTING.md`](CONTRIBUTING.md) and the [safety invariants](docs/safety-invariants.md)
before opening a pull request.

## Project status and licensing

Ludarium is release-candidate software. Back up app data before upgrades and qualify optional native
players against your own hardware. First-party source code in this repository is licensed under
**AGPL-3.0-or-later**; see [`LICENSE`](LICENSE). Third-party components and assets remain subject to
their own documented terms.

Third-party and generated visual assets are documented in
[`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md) and their adjacent provenance records. Game metadata,
DAT files, ROMs, firmware and proprietary keys are not part of the project.
