# Changelog

## 0.4.48-rc.1 — Library browsing and first-run safety

- Mobile search can be closed directly and retried after service failures. Library filters fit narrow screens, and closing a game returns to the same catalog context.
- Browser players report startup success and failure from the emulator frame. Short landscape viewports give the game more room, with a retry after startup faults.
- File details expose related media, archive members, exact duplicate locations and recorded hashes. Activity reports SHA-256 coverage per library.
- Home shows completion beside the last-played title and the platform shelf shows the size of each collection. Library results show when playability is still being checked. Clearing an empty filtered view restores the catalog.
- All Compose library mounts require an existing host directory and mount it read-only. The installation guide now walks through the first scan and uses the current sidecar profiles.
- Candidate builds use the committed source tree and verify the image revision. Their backups stay in candidate storage and a cancelled bootstrap scan fails the gate.
- Updated the frontend test lockfile to use ws 8.23.1 for the development-only WebSocket dependency. [Security advisory](https://github.com/advisories/GHSA-37g9-w4hg-h9qr)

## 0.4.47-rc.1 — Switch 2 stream status and cover recovery

- The proxied Switch 2 player reports the stream connection separately from the embedded page and allows reloading the player after the page opens.
- General catalog views use the selected artwork's own platform to validate its cover proportions. Undecodable images display the existing placeholders.
- Added sourced covers for two Switch 2 titles and four PlayStation 4 titles that were absent from the catalog.

## 0.4.46-rc.1 — Switch 2 replay and Full HD

- Play can replace a disconnected Eglantine session once its reconnect window has passed.
- The Switch 2 sidecar uses Pixman for its nested display and streams at 1920 × 1080 by default. The NVIDIA encoder remains available.

## 0.4.45-rc.1 — Library organisation: the proposal

- Settings → **Library organisation** shows how the `roms/` folder of the games library would look with one folder per game inside each console folder: `roms/<console folder>/<Title>/<original file name>` (ADR 0101). Per console it lists every proposed move as "from → to" with its reason, and what stays for review and why.
- **Nothing moves.** Ludarium stays read-only; there is no approve button. Moving files needs the owner's approval and a separate organiser, which come in a later release.
- Console folders keep their names (`switch`, `switch 2`, `ngc`, `PSV`, …); when two folders hold one platform the one with the most files is kept and the reason says so. File names never change.
- What belongs together stays together: a game folder, a cue sheet with its tracks, a playlist with its discs, a Switch base game with its updates and DLC, and notes or checksums beside a game. If one file of a group cannot be placed, the whole group stays for review.
- Stays for review: files without a linked game, an uncertain platform, a file of another platform inside a console folder, a folder or archive holding several games, a target that is taken, two files landing on one path and two games whose titles make the same folder name. PC, PS4 and PS5 are never touched.
- New read-only route `GET /system/rom-organisation/plan?platform=` with a SHA-256 digest of the plan, so a later approval can be bound to exactly the plan that was shown. The catalog is read one platform at a time in pages.

## 0.4.44-rc.1 — Switch 2 NUPs without a version tag

- A Switch 2 NUP whose name carries only the title id (`[010015100B514000].nup`, no `[v…]`) is now recognised as its base game, so Super Mario Bros. Wonder (Switch 2 Edition) can start. The base-title suffix `000` still separates base games from updates and DLC, and two copies of the same NUP still fail closed as ambiguous.
- `SWITCH2_EMBED_ORIGIN` is documented: behind a public HTTPS reverse proxy the Switch 2 player needs its own HTTPS host, as the Switch player does.

## 0.4.43-rc.1 — Emulator sidecars as their own compose project

- Switch 2 (Eglantine), Dolphin (GameCube, Wii) and the emulator updater move into `deploy/compose.sidecars.yml`, a compose project beside Ludarium that the deploy controller does not manage, because the controller cannot add a container to the Ludarium project (ADR 0100). `deploy/sidecars-up.sh` starts them, chosen with `SIDECAR_PROFILES`.
- Ludarium reaches them on the shared network `ludarium-sidecars`; a sidecar that does not run keeps its player closed and never blocks the library. Ludarium no longer waits for Dolphin's health.
- `compose.dolphin.yml` is gone. Dolphin has its own image tag (`dolphin-controller:0.1.0-rc.1`) and default ports 1265 (desktop) and 1268 (embedded player).

## 0.4.42-rc.1 — Switch 2 switched on

- No code changes. This release carries the Switch 2 settings into production: Ludarium now starts Switch 2 games in the `Ludarium-Switch2` sidecar (Eglantine), which runs on Tower on the NVIDIA GPU with the owner's Switch 2 firmware installed.

## 0.4.41-rc.1 — Switch 2 through Eglantine

- New platform **Nintendo Switch 2**. NSP/XCI files in a library folder named `switch 2` (or `switch2`) are Switch 2 games; Switch 2 uses the same containers as Switch 1, so the folder decides (ADR 0099).
- Switch 2 games play in a second sidecar, `Ludarium-Switch2`, running Eglantine `v0.1.0-rc4` on the NVIDIA GPU, the same way Switch games play in Eden: **Play in Eglantine** on the game page.
- Switch 2 keys are their own firmware slots and go only to the Switch 2 sidecar.
- Eglantine's `.nup` bundles (base game with updates) are recognised by their signature and start in Eglantine.
- The sidecar is optional: it starts only with `COMPOSE_PROFILES=switch2` and the `SWITCH2_*` settings, and refuses to start a title when the host's NVIDIA driver differs from the one in its image.
- The emulator updater also checks Eglantine releases.


## 0.4.40-rc.1 — Emulator updates from Settings

- Settings → Emulators shows, per emulator, whether a newer version exists and when that was last checked. Eden and Dolphin are now checked too, by their image.
- **Prepare update** asks the new updater container beside Ludarium to open a pull request that moves the pin and raises the release. It goes live only after the gate has passed and the owner merges it (ADR 0098).
- The updater is the only part with outside access and the only holder of a Gitea token. Without a token it only reports.

## 0.4.39-rc.1 — a PC that matches the consoles, and a readable description

- Windows PC is shown as a standalone gaming tower on a transparent background, like the consoles beside it, instead of a photo taken in a shop with brand signs behind it. The image is a CC BY-SA 4.0 derivative with the maker's mark removed; its source is recorded in `public/platforms/README.md`.
- Game details: the description reads as prose at 15 px with comfortable line spacing and lines of at most 70 characters, and the other facts are 13 px instead of 11 px.


## 0.4.38-rc.1 — Recently added without the empty band

- Recently added on Home lines its covers up on one height, each at its own width. Wide handheld boxes no longer sit low in a tall frame with an empty band above the row, and the titles under them have more room.


## 0.4.37-rc.1 — Home after a look with real covers

- Recently added on Home shows only games that have a cover. Games without art, often still named after their files, showed a tall letter tile beside the real covers.
- Collection at a glance: the map shows the four largest platforms and the rest together, so every region is large enough to name. Small regions no longer spill over their neighbours, the labels are in sentence case and the figures use the normal typeface.
- Fixed: on a phone the regions squeezed their name, count and size into a narrow column. They are one line each again.


## 0.4.36-rc.1 — flat, square and calm, with the covers first

Covers first (ADR 0097, after RomM):
- The library grid shows covers at their own proportions, with no card around them and only the title and platform underneath. It is denser, and the filter bar no longer sticks to the top.
- Home gains a row of recently added covers and a row of platforms with their hardware. The game you are playing gets a full cover.
- Game details open as a game page: wider, with the game's own cover blurred behind the top, a large cover and title, play straight under the title, and underlined tabs.
- A library filtered to one platform opens with its hardware, game count and size on disk.
- Softer colours: the purples keep their lightness but lose more than half their saturation, and the amber is calmer.
- Finish: the game page's hero runs edge to edge with the close button over it, and the game you are playing on Home carries its cover blurred behind it. Recent games share one thumbnail size, platform chips show names and counts, the library filters are one slim row on a wide screen, page tabs are underlined, and progress bars are one colour.

Look (ADR 0096):
- Surfaces are flat: no gradients, glows, blur or resting shadows. Only the drawer, dialogs and menus cast a shadow, and nothing lifts on hover.
- Fewer boxes and no decoration that carried no information: the page glows, rings, orbs, the texture behind game details, the empty-state illustrations and the looping film on Home are gone (2.3 MB less in the image).
- Labels that repeated their heading are removed, and the rest are in sentence case.
- One 36 px control height in the library filters. The delete button no longer shows as the browser's grey button.
- Light theme: Home status, game details and the Attention summary follow the theme with readable text, at least 4.5:1 on every main page.
- Phone: the bottom bar is flat, and Search no longer sticks out above it.


## 0.4.35-rc.1 — Play in Eden starts again, and squarer frames

- Fixed: "Play in Eden" did nothing when a Switch game's details were opened by link or from Home. The button looked the player up on the library page behind the drawer, did not find the game there and stopped without a request or a message. It now uses what the details already know.
- Fixed: when Eden refused to start, the reason never reached the open details. It is shown there now.
- Frames, cards and panels have 4 px corners, buttons and fields 3 px and small labels 2 px, instead of 7 to 28 px. Cards no longer lift on hover, and the Home figures are flat tiles without the decorative rings.


## Switch sidecar 0.4.10-rc.1 — Eden runs only while you play

Ludarium itself stays 0.4.34-rc.1; only the Switch sidecar image changes (ADR 0095).
- Eden no longer runs in the background. It starts when a Switch game is opened and stops when the session ends. At rest the sidecar used 4.8 % of a core and now uses about 1 %.
- The display is found even though Xwayland now starts only when Eden opens a window.
- The image installs Debian's security updates and newer Pillow and certifi in the stream server. Of 27 Critical findings that the production image 0.4.9 has today, 21 are fixed; the other six are documented as not reachable in this container.


## 0.4.34-rc.1 — a look of its own, and lighter on the machine

Look (ADR 0094):
- Ludarium has a mark: an amber tile with an L that is also a shelf and a play button. It replaces the letter in the sidebar, on the sign-in page and in empty states, and the default Vite icon in the browser tab.
- A new palette, deep plum with an amber accent, in both themes. About 800 hard-coded navy and blue colours were moved onto it with their contrast kept.
- New type: Bricolage Grotesque for headings, IBM Plex Sans for text.
- The Library opens with a heading instead of a photograph band, and Attention and Activity open with their work instead of an explanation diagram.
- A primary button that cannot be used yet looks unavailable instead of a faded accent.
- On a phone the sign-in form starts in the first screen.
- A game added by hand, without any version, no longer reads "0 versions · file missing".

Lighter:
- Four animations that ran on every page without end are gone, among them two full-screen blurred glows. Opening a page is one short fade instead of each section sliding in for 0.7 seconds. Cards no longer blur what is behind them.
- The database pool keeps at most 32 connections, down from 50, and returns an idle one after a minute instead of five.


## 0.4.33-rc.1 — Home no longer jumps while it loads

- 0.4.32 showed the full archive hero for the first five to seven seconds and then jumped to "Jump back in", because the recent games waited for every other Home section, the storage overview included.
- The recent games and what can start them are now asked for on their own. Until they answer, Home holds the place for play with a placeholder in its shape and shows the status as the compact row.
- The full archive hero appears only once it is known that nothing has been played.


## 0.4.32-rc.1 — Home puts play first

- With a game to resume, Home opens on "Jump back in": the most recently played game large, with its Resume or Play button, and the other recent games beside it.
- A link names how many games are ready to play and opens the Library filtered to them. The Library now accepts `playable=true` in its address for that.
- The archive status moves under it as one compact row with the same counts and the same action. The film and the archive scene are left out there.
- Without any play history, or without a library, Home keeps the full archive hero, because upkeep is then the real next step.


## 0.4.31-rc.1 — the text floor, completed

- 0.4.30 raised small text only where the stylesheet wrote `font-size`. Sizes set through the `font` shorthand stayed at 7 to 10 pixels: the storage map on Home, the navigation labels and the source list. Those are now 11 pixels too.
- `<small>` without a size of its own no longer shrinks below 11 pixels.


## 0.4.30-rc.1 — interface defects from a review of the live app

- On a phone the step diagram on Attention showed one stray step. It now shows the first, the current and the last step.
- On a touch screen the selection boxes no longer sit on every cover. Library actions has Select games, which shows them; Stop selecting hides them and clears the selection.
- The game details no longer count a version whose file is gone as a stored copy: it says "1 version · file missing".
- The Library tabs use the same words on a phone as on a desktop: Collections and Windows instead of Sets and PC. All five fit on a 375-pixel screen.
- No text is smaller than 11 pixels. It went down to 7.
- Compact buttons are 44 pixels high on a phone.
- Dutch: the session count on Home and two attention rows were left in English.


## 0.4.29-rc.1 — sign in with a password

Sign-in (ADR 0093):
- The administrator can set a password in Settings, under Sign-in, and sign in with it. Only a hash is stored.
- Until a password is set, nothing changes: the administrator token is the only way in.
- The token keeps working for scripts and is the way back in after a forgotten password. Its 32-character minimum is unchanged.
- Password guesses are limited to 5 per minute, and 10 wrong passwords in a row pause password sign-in for 15 minutes.
- Changing the password from a session counts wrong current passwords towards the same limits, so a stolen session cannot guess its way to the password.
- A session that was signed out stops working at once, and a sign-in that overlaps a password change does not survive it.
- Signing out ends the session on the server. Setting a password signs out every device, and Settings can do the same on request.
- Schema 31 adds two tables and nothing else, so a rollback to 0.4.28 keeps working.

Runtime:
- The shipped ASP.NET Core runtime moves from 10.0.13 to 10.0.15, which fixes three High advisories; the rebuilt base also picks up the fixed `apt`. `Microsoft.AspNetCore.OpenApi`, `Microsoft.AspNetCore.Mvc.Testing` and `System.IO.Hashing` follow to 10.0.15 and `Microsoft.OpenApi` to 2.13.0.


## 0.4.28-rc.1 — counters that mean what they say

- Files covered by a bundle's question, such as the data of an extracted title, no longer count as unidentified on Home, in Attention or in the health summary.
- An open question stays current: a later scan updates what it describes, such as the number of files in a title. An answered question stays as it was.


## 0.4.27-rc.1 — fewer questions, Dolphin preparation

Library (ADR 0092):
- An extracted PS4/PS5 title is one question for its whole folder, instead of one per file below it.
- The same ROM in two folders no longer makes a game unplayable.

Dolphin (ADR 0056):
- `deploy/run-dolphin-gate.sh` qualifies the sidecar against one real game. It has not run yet.
- The sidecar gets a provisional memory limit, only its own render node, and defaults that fit Tower. It is still not deployed.


## 0.4.26-rc.1 — emulator versions

Emulators (ADR 0091):
- Settings → Emulators lists each installed emulator with its version, source and platforms.
- `deploy/check_emulator_updates.py` compares the pinned versions with upstream and can move a pin, so an update arrives as a tested release. Ludarium itself stays offline.


## 0.4.25-rc.1 — emulator settings

Browser play (ADR 0089):
- Settings → Emulators sets defaults per platform: screen filter, VSync, rewind, fast-forward and slow-motion speed, and automatic save.
- A game can override them on its Data tab. Its settings follow it through a merge.
- PS2 and N64 use dedicated players and do not have these settings.

Large PlayStation games (ADR 0090):
- A disc set no longer goes through the unzip worker, which crashed the browser tab at about 600 MB. Crash Bandicoot and Spider-Man (730 MB) now start.


## 0.4.24-rc.1 — PlayStation games that really play

Browser play (ADR 0088):
- A PlayStation game whose scan linked a track now plays through the CUE sheet beside it. This was the reason most PlayStation games stayed refused after 0.4.23.
- Byte-identical copies of one disc in two folders no longer block a game. Different discs still do.
- A CUE sheet may name up to 99 files instead of 32.


## 0.4.23-rc.1 — disk warning, backup window, more playable formats

Operations (ADR 0087):
- Scheduled backups run once per maintenance window instead of about five minutes later each day, return to the night by themselves after a restart, and catch up after a missed window.
- `/system/health` reports free space per mount (Low under 20 GiB, Critical under 5 GiB); Attention warns and Settings → System shows each mount. Scheduled scans and hashing wait while the disk is critically low.

Browser play:
- SNES `.smc` and PlayStation `.cue` sets are playable, each proven by a deterministic fixture in the real core. PSP `.iso` did not pass and stays unavailable with its explanation.
- A session no longer gets a server error when the online cheat database cannot be reached; it simply has no cheats.


## 0.4.22-rc.1 — API contract and hardening

API contract and route groups (ADR 0086):
- Every API refusal is an RFC 7807 `application/problem+json` body: a stable `title`, a specific `detail`, and recovery data such as the folder-exclusion `preview` as extension members. This covers 400, 401, 404, 409 and 429, and request bodies that cannot be read.
- A contract suite on the real host and a PostgreSQL container proves three things: every `/api/` route requires the administrator token, refusals are problem details, and the OpenAPI document matches a committed snapshot.
- `Program.cs` is split into seven route groups, with no route changes (the snapshot is unchanged).

Security:
- Both images set `LUDARIUM_LIBRARY_ROOT=/library`; library paths outside it are refused, including `..` escapes.
- The entrypoint refuses a non-numeric or root `PUID`/`PGID` (exit 78, before PostgreSQL).


## 0.4.21-rc.1 — operator workflow and data lifecycle

Classifier coverage for the unknown files that remained after the first 0.4.20-rc.1 scan (ADR 0077):
- Scene RAR sets continue past `.t99` up to `.z99`; Nintendo 64 `.v64`/`.z64` ROMs are never mistaken for volumes.
- RAR 5 `name.partN.rar` sets are grouped, with `part1` as the first volume.
- A 3DS `metadata.json` beside a 3DS archive is support content, as it already was beside a loose ROM.
- Repacker payload names (`fg-*.bin`, `elamigos-*.bin`) identify an installer: the only executable beside them is its bootstrapper, and a repack without one is an incomplete bundle with a single review.
- An incomplete Windows installer asks one question for the bundle instead of one per payload.
- Extracted PS4/PS5 title folders (`eboot.bin` beside `sce_sys`/`sce_module`) become one `ExtractedTitle` bundle with one review.
- `Cracks/`, `SFV/` and `SFVs/` folders are support content.

Scheduled catalog backups (ADR 0078):
- A verified `pg_dump` of the catalog is written to the new `/app/backups` mount daily by default, with a `.sha256` sidecar and owner-only permissions, and only the newest seven are kept.
- Settings → Backups sets the schedule (off, 6 h, 12 h, daily, weekly) and retention, lists the backups and starts one on demand; `GET/POST /api/v1/system/backups`.
- Compose mounts `${LUDARIUM_BACKUP_ROOT:-${LUDARIUM_DATA_ROOT}/backups}`; point it at another pool for an off-pool copy.

Background hash backlog (ADR 0079):
- Files a Quick scan left unhashed get their SHA-256 (and catalog-compatible SHA-1/CRC32) identity in 10-minute slices at a capped read rate (default 40 MB/s), yielding to any waiting scan and resuming from a cursor.
- Runs automatically in a nightly maintenance window (default 01:00–07:00), or on demand from Settings → Scanning; `GET/POST /api/v1/system/hash-backlog`.
- Changed or vanished files are skipped and left to the next scan; disabled libraries are never read.

Worker health and scheduling (ADR 0080):
- `/api/v1/system/health` reports the background worker as Starting, Idle, Working or Stalled (no progress for 30 minutes); Attention shows a warning while it is stalled.
- Opt-in nightly Quick scans of every enabled library in the maintenance window (Settings → Scanning), one per library per night.

Retention (ADR 0081):
- The stored review, audit and export retention periods are now applied nightly. Only system-resolved reviews, undo snapshots and old audit events are deleted; operator-resolved reviews and creation/merge provenance are kept. Only Ludarium's own export file names are pruned.

Cover clean-up (ADR 0082):
- Game-wide covers left from before per-platform selection are deselected after each artwork run when a platform cover exists (never uploads or manual choices; audited). A request without a platform falls back to the best platform cover.

Attention (ADR 0083):
- Review groups follow title folders (`roms/<platform>/<title>/*`, `PC/<title>/*`, `<release>/*`) or, on request, exact folders.
- Reviews from disabled libraries are hidden unless "Include disabled libraries" is on.
- Every group shows the exact scope of a decision first (reviews, files, size, libraries, platforms, sample paths); `POST /api/v1/review-groups/preview`.
- "Recent bulk decisions" lists the latest operations with undo for each; `GET /api/v1/review-operations`.

Game deduplication (ADR 0084, schema 29):
- The scan builds a title's key after stripping release-group, region and platform suffixes, so `Game [U]` and `Game (Europe)` are one game and stay one.
- Settings → Duplicate games lists titles with several game records, previews a merge (what moves, conflicting operator decisions block it) and merges with the previewed versions; every merge can be undone exactly while the game has not changed since. Links to missing games can be removed.
- Schema 29 adds the `game_merges` history table only; 0.4.20 remains rollback-compatible.

Data root and catalog health (ADR 0085):
- **Breaking for deployments:** `LUDARIUM_DATA_ROOT` is required and must lie outside the source checkout; Ludarium refuses to start (exit 78, before PostgreSQL) on the checkout's own `deploy/data`. `deploy/verify-data-root.sh` checks a candidate root.
- `GET /api/v1/system/catalog-health` and a Providers & catalogs card in Settings → System & diagnostics show one state (Healthy, Needs attention, Offline, Not configured) with concrete issues; `/system/health` carries the state.


## 0.4.20-rc.1 — platform audit improvements

Driven by the four-part audit in `docs/48_0.4.20_PLATFORM_AUDIT.md`.

Performance and efficiency
- Schema 28: indexes for artifact evidence, archive members, findings and bundle membership; the evidence dedupe during scans is no longer a full-table scan per insert. The two historical whole-table dedupe migrations now run once instead of at every start.
- The dashboard summary is a single aggregate pass and is cached for two seconds across `/system/status` and `/system/storage`; `/system/metrics` counts in SQL instead of loading rows.
- The background worker asks for the oldest runnable scan with one indexed query and backs off to five seconds when idle.
- Scans persist progress and check pause/cancel at most every 250 files or one second through an atomic merge that can no longer overwrite a pause or cancel.
- Play-capability batches run with bounded concurrency; library file reads use a 16 KiB buffer instead of 1 MiB; hashed static assets are served immutable and compressed.

Correctness
- Files that were Missing and return unchanged become Present again with provenance; integrity scans always rehash; path tracking is case-sensitive on Linux.
- Scan-raised review records close automatically when their cause disappears and reopen if it returns; operator decisions are never touched.
- The artwork queue only considers the selected cover, operator selections are marked manually verified and never replaced by enrichment, and both artwork review lists page.
- Identical copies are no longer merged as moves; paths and titles starting with `[` no longer break scans; en-dash title suffixes are stripped.
- Wii WAD (signature), PS4/PS5 PKG (signature) and Wii U WUA are classified, each proven by a synthetic fixture.
- Refresh actions only reuse queued or running jobs, so a failed refresh can be retried.

Runtime and operations
- Readiness accepts a compatibility window (schema 27–28) and an explicit compatibility record, so rollbacks across additive migrations no longer hang; readiness also checks that app data is writable.
- `--validate-config` runs before PostgreSQL starts and exits 78 on a bad configuration instead of crash-looping.
- Shutdown stops the API first and PostgreSQL with a fast shutdown, with a 90 s stop grace period; scans interrupted by a host stop resume after restart instead of ending cancelled.
- PostgreSQL listens on loopback only and `pg_hba.conf` is restricted to local connections on every start; conservative PostgreSQL settings, compose resource limits, rotated logs, a tolerant healthcheck and timestamped logs with routine polls at Debug.
- Revision build arguments sit at the end of the image, so documentation-only commits reuse cached layers.

Security
- Every server-side metadata and artwork fetch refuses private, loopback and link-local addresses, follows redirects only after re-checking each hop, and keeps per-provider host allowlists.
- Scan pause, resume and cancel are atomic state transitions; invalid transitions return 409.
- ASP.NET Core packages aligned with the 10.0.13 runtime; SharpCompress 0.50.7 and OpenMcdf 3.3.0 for untrusted archive and MSI parsing.

Classification and data quality
- Scene multi-volume RAR sets are recognised by signature and grouped as one archive set; members of complete bundles are classified by their role; repack helpers and 3DS `metadata.json` become support files. On a production-shaped synthetic library one scan reduces unknown files from 1,052 to 6.
- Files that are still unknown are re-identified on every scan, so improved rules apply without a content change.
- System-raised review questions close when their cause is gone (reclassified, ignored, covered by a bundle, superseded) and stale "content type is unknown" findings are retired with an audit record.
- Titles drop GoodTools tags and scene suffixes, and games match on a key that ignores ™/®/©, case and spacing.
- "Exclude folder" refuses exclusions that would hide other present files (with a preview endpoint), and "Accept platform" sets the media type as well.

Interface
- Every Library view and Settings section recovers from API failures with a retry; Home no longer reports a healthy archive before status has loaded; layout-shaped skeletons.
- Focus returns to the originating card when a drawer closes; overlays keep later content inert; scan progress is exposed as accessible progress bars with visible stage text; live regions stay mounted; focus is never hidden under sticky bars; touch targets enlarged; severity not shown by colour alone.
- Dutch: assembled strings, document title and landmarks are translated (untranslated strings 336 → 37 across 46 states; axe violations 12 → 0 across 92 states).
- Light theme: always-dark surfaces use their own readable tokens (hero chips, avatar, badges, play panel, undo bar), verified by a pixel-level contrast check; Wishlist light theme fixed.
- Route-level error boundaries keep the shell usable; Attention can resolve any review group with a note and undo.
- Game detail no longer fires every request twice; Activity polls only while work is active and pauses in hidden tabs; the hero video and players load only when appropriate.
- Pluralisation, numbers and dates follow the selected language; clearer play and provenance wording; skip link, visible focus ring, safe-area support and an account menu instead of one-click sign-out. TypeScript strict mode is on.


## 0.4.19-rc.9 — hardening closeout

- Makes browser-play capacity admission atomic in PostgreSQL and proves concurrent starts cannot exceed the configured session budget.
- Determines M3U/CUE/single-artifact candidate uniqueness over the complete linked set before bounding query results, so late descriptors can never be hidden by pagination.
- Persists native remote-player capability descriptors and SHA-256 token hashes in app-owned state so API restarts preserve authorization and revocation state without storing plaintext capability tokens.
- Adds a restrictive Content Security Policy and `no-referrer` policy to the main application shell while leaving the isolated emulator pages on their dedicated cross-origin contract.
- Binds selected app-owned artwork validators to SHA-256 content identity instead of byte length, preventing equal-length cover replacements from reusing a stale ETag.
- Removes the unused template `Ludarium.Worker` project; the production scan and durable-job loop remains the hosted `ScanWorker` in the API process.
- Extends secret scanning from the materialized source tree to all reachable Git history and requires non-shallow release-security checkouts.
- Keeps the docs-only pull-request fast path while retaining source validation for runtime changes and exact-image security validation before production promotion.
- Makes the current single-administrator reverse-proxy throttling model explicit: the direct connection peer owns the deployment-wide budget instead of trusting spoofable forwarded client addresses without configured trusted proxies.
- Builds Play!.js from the pinned upstream source revision `d44bfa18` with the upstream Emscripten 4.0.1 toolchain instead of downloading mutable official web-build binaries, and records the source commit, toolchain digest and produced hashes in the image provenance.
- Makes real PS2 qualification part of every managed `full` gate: the exact candidate must boot the deterministic PS2SDK ISO in Play!.js under headless Chromium from a read-only source mount before the release can pass.
- Aligns Compose, Dolphin, Unraid and DockerMan release identity on `0.4.19-rc.9` and stores native player session state under app-owned `/app/data`.


## Historical changelog

The complete pre-rc.9 development and release history is retained unchanged in `docs/archive/CHANGELOG_PRE_RC9.md`.
