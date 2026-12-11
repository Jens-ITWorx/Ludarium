# Safety invariants

These rules hold for every Ludarium release. Code, tests and architecture decision records refer to
them by number, so keep the numbering stable.

1. Ludarium never executes scanned Windows installers, scripts or native executables. A ROM the user
   selects may be streamed to an isolated, allowlisted browser-emulation service. Source libraries stay
   read-only, playback needs an explicit user action, and unsupported content fails closed.
2. Source game libraries are mounted read-only by default.
3. Ludarium never renames, moves, deletes, extracts into, patches or otherwise changes source files.
4. Every derived classification and match keeps its evidence and provenance.
5. Uncertain records are never merged silently. Low-confidence decisions become review items.
6. Scans are resumable, cancellable and idempotent.
7. A restart does not lose committed scan progress or corrupt active state.
8. Large libraries never require loading all artifacts into memory.
9. Ludarium has no cloud requirement, telemetry or external authentication dependency.
10. A format is only claimed as supported when a deterministic test fixture proves it.
11. Manual overrides survive rescans.
12. The interface follows the design system, motion rules and illustration guidance in
    [`docs/design`](design/).
13. Security controls and tests are never weakened to make a release gate pass.
