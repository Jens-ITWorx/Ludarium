# Third-party and generated media notices

Ludarium bundles visual assets so its interface remains local and does not contact image hosts at
runtime. These assets do not imply endorsement by a platform vendor.

The platform photographs and their licenses are listed in
`src/Ludarium.Web/public/platforms/README.md`. Most are public-domain photographs by Evan-Amos. The
PlayStation 5 image is licensed under CC BY-SA 4.0, with the original credited to Osh33m and the
retouched transparent version to Soberian. Ludarium resizes images for web delivery without changing
their subject matter; share-alike terms continue to apply to derivatives of that image.

Background-extracted and generated hardware portraits are documented in
`src/Ludarium.Web/public/platforms/PROVENANCE.md`. Decorative Living Archive media and its generation
records are documented in `src/Ludarium.Web/public/brand/PROVENANCE.md`. The prompts excluded people,
logos, copyrighted characters and game screenshots. Those provenance records must remain next to any
redistribution of the assets.

Browser emulator components copied into release images retain their upstream license and provenance
files in the image. Ludarium does not bundle games, firmware, console keys, provider datasets or
third-party credentials.

## Component inventory

First-party Ludarium code is AGPL-3.0-or-later (see `LICENSE` and `docs/licensing.md`). The table lists
the third-party components Ludarium ships or runs. "Upstream-declared" means the license as the
upstream project states it; it has **not** been independently verified for the exact build shipped.
Open compliance gaps are tracked in `docs/licensing.md` and repeated in the last column.

| Component | Version / pin | License | Where used | Gap |
| --- | --- | --- | --- | --- |
| EmulatorJS | 4.2.3 (release archive, SHA-256 pinned in `Dockerfile`) | GPL-3.0 (upstream-declared) | Browser play runtime in the app image | No source offer yet |
| EmulatorJS cores `fceumm`, `gambatte`, `pcsx_rearmed`, `mednafen_psx_hw` | From EmulatorJS 4.2.3 | GPL-2.0 (upstream-declared, unverified) | Browser play (NES, Game Boy, PlayStation) | Unverified per build; no source offer yet |
| EmulatorJS core `ppsspp` | From EmulatorJS 4.2.3 | GPL-2.0-or-later (upstream-declared, unverified) | Browser play (PSP) | Unverified per build; no source offer yet |
| EmulatorJS core `melonds` | From EmulatorJS 4.2.3 | GPL-3.0 (upstream-declared, unverified) | Browser play (Nintendo DS) | Unverified per build; no source offer yet |
| EmulatorJS core `mgba` | From EmulatorJS 4.2.3 | MPL-2.0 (upstream-declared, unverified) | Browser play (Game Boy Advance) | Unverified per build |
| EmulatorJS core `snes9x` | From EmulatorJS 4.2.3 | Snes9x license, **non-commercial** (upstream-declared) | Browser play (SNES), separate work | Non-commercial: never distribute commercially |
| EmulatorJS core `genesis_plus_gx` | From EmulatorJS 4.2.3 | Genesis Plus GX license, **non-commercial** (upstream-declared) | Browser play (Sega 8/16-bit), separate work | Non-commercial: never distribute commercially |
| Play! (Play.js) | Source commit `1f27232772e484bfb79364b751b84f41f4c87481` | BSD-2-Clause (upstream-declared; `LICENSE.txt` shipped) | Browser play (PlayStation 2) | Submodule notices not collected |
| N64Wasm | Commit `bfac222f8a27287022844b47000328531834e9c1` (files SHA-256 pinned) | Per pinned upstream `LICENSE` (shipped; not reviewed) | Browser play (Nintendo 64) | License and bundled-code terms unreviewed |
| IBM Plex Sans (`@fontsource-variable/ibm-plex-sans`) | 5.3.0 | OFL-1.1 | Web interface text typeface | OFL text not shipped with built assets |
| Bricolage Grotesque (`@fontsource-variable/bricolage-grotesque`) | 5.3.0 | OFL-1.1 | Web interface display typeface | OFL text not shipped with built assets |
| React, React DOM | 19.2.8 | MIT | Web interface | — |
| Npgsql | 10.0.3 | PostgreSQL License | Database access | — |
| YARP (`Yarp.ReverseProxy`) | 2.3.0 | MIT | Native remote player proxy | — |
| SharpCompress | 0.50.7 | MIT | Archive inspection (7z) of untrusted library content | — |
| OpenMcdf | 3.3.0 | MPL-2.0 | MSI / compound-file inspection of untrusted library content | — |
| System.IO.Hashing | 10.0.13 | MIT | CRC32 hashing | — |
| Microsoft.AspNetCore.OpenApi, Microsoft.OpenApi | 10.0.13, 2.12.2 | MIT | OpenAPI document | — |
| .NET / ASP.NET Core runtime | aspnet 10.0.13 base image | MIT | Application runtime | — |
| Dolphin (LinuxServer.io image) | `lscr.io/linuxserver/dolphin:2609b-ls92`, digest pinned | GPL-2.0-or-later (upstream-declared) | Optional native player sidecar | No GPL source offer for a published sidecar image |
| Eden (LinuxServer.io image) | `lscr.io/linuxserver/eden`, digest pinned | GPL-3.0-or-later (upstream-declared) | Optional native player sidecar | No GPL source offer for a published sidecar image |

Versions in this table must change together with `*.csproj`, `packages.lock.json`, `package.json`,
`package-lock.json` and the Dockerfiles. Development-only tools (test frameworks, Vite, Playwright,
Testcontainers) are not distributed and are not listed.
