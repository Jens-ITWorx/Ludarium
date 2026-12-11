# ADR 0103 — Mobile player and verification status

Status: Accepted (2026-12-02)

The browser can report an iframe load even when the response is an error page. Each bundled player now reports its latest startup state after a request from its same-origin parent. The browser shell accepts replies only from its own frame and origin. Messages carry startup state. The boot document, scoped capability and emulator remain responsible for content delivery and saves. The shell offers a fresh iframe load when the player fails or times out. PSP retains the isolated standalone flow required by threaded WebAssembly.

On phones, search exposes a dismiss action and distinguishes a failed request from an empty result. Library controls reflow in one viewport, and game details retain their library context on close. The mobile browser gate exercises the normal entry points with injected service and player failures.

Library health reports SHA-256 coverage among present catalog files per source, including dormant sources. The artifact drawer identifies the last recorded hash observation for the stored content identity. A prior hash can belong to another byte-identical copy. Source-wide verification dates and recent availability therefore remain separate evidence.
