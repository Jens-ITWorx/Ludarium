import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

// Vitest transforms a CSS import, so the guard reads the stylesheet as the text it is.
const css = readFileSync(join(process.cwd(), "src/styles/app.css"), "utf8");
const artworkQuality = readFileSync(join(process.cwd(), "../Ludarium.Application/ArtworkQuality.cs"), "utf8");
const platformCatalog = readFileSync(join(process.cwd(), "../Ludarium.Infrastructure/PostgresStore.LibraryExperience.cs"), "utf8");
const rawHex = () => css.match(/#[0-9a-fA-F]{3,8}\b/g) ?? [];

function canonicalPlatformIds() {
  const catalog = /BuiltInPlatforms\s*=\s*\[([\s\S]*?)\n\s*\];/.exec(platformCatalog)?.[1] ?? "";
  return [...catalog.matchAll(/\("([^"]+)",\s*"[^"]+",\s*"[^"]+",\s*\[/g)].map((match) => match[1]);
}

function backendRetailProfiles() {
  const profiles = new Map<string, string>();
  const matrix = /RetailRatios\s*=\s*\n?\s*new Dictionary[^\{]+\{([\s\S]*?)\n\s*\};/.exec(artworkQuality)?.[1] ?? "";
  for (const match of matrix.matchAll(/\["([^"]+)"\]\s*=\s*(\d+)m\s*\/\s*(\d+)m/g))
    profiles.set(match[1], `${match[2]} / ${match[3]}`);
  return profiles;
}

function stylesheetRetailProfiles() {
  const profiles = new Map<string, string>();
  const duplicates: string[] = [];
  const rule = /:is\(\.cover, \.retail-cover\):is\(([^}]+)\)\s*\{\s*--platform-cover-ratio:\s*(\d+)\s*\/\s*(\d+);\s*\}/g;
  for (const match of css.matchAll(rule)) {
    for (const selector of match[1].matchAll(/\[data-platform="([^"]+)"\]/g)) {
      if (profiles.has(selector[1])) duplicates.push(selector[1]);
      profiles.set(selector[1], `${match[2]} / ${match[3]}`);
    }
  }
  return { profiles, duplicates };
}

/**
 * Guards on the stylesheet itself.
 *
 * Light-theme contrast has regressed repeatedly — the platform rail, the mobile navigation and the
 * playability footnote all had to be repaired after release. The cause is structural: components
 * hard-code colours instead of consuming tokens, so every new component is a new theme bug waiting
 * to be found by a person. These checks make that debt visible and stop it growing.
 */
describe("stylesheet", () => {
  /**
   * A ratchet, not a target. Lower it whenever colours are tokenised; never raise it.
   * The end state is a stylesheet whose colours all come from `:root`, so a theme is defined once.
   */
  const rawHexBudget = 808;

  it("does not add hard-coded colours", () => {
    expect(rawHex().length).toBeLessThanOrEqual(rawHexBudget);
  });

  it("stacks a confirmation above the surface that asked the question", () => {
    // Sharing the overlay stacking level put the dialog behind the drawer or form that opened it:
    // focus moved into it, but a pointer could never reach its buttons.
    const overlay = Number(/\.overlay,\s*\.search-overlay\s*\{[^}]*z-index:\s*(\d+)/.exec(css)?.[1]);
    const confirm = Number(/\.confirm-overlay\s*\{[^}]*z-index:\s*(\d+)/.exec(css)?.[1]);

    expect(overlay).toBeGreaterThan(0);
    expect(confirm).toBeGreaterThan(overlay);
  });

  it("raises modal surfaces above the mobile navigation stacking context", () => {
    expect(css).toContain(".app-shell > main:has(.overlay, .search-overlay) { z-index: 2; }");
  });

  it("keeps primary actions visually primary inside action groups", () => {
    expect(css).toContain(":is(.dialog-actions, .inline-actions, .row-actions, .pager) .primary");
  });

  it("defines every colour token in both themes", () => {
    const dark = css.match(/:root\s*\{([\s\S]*?)\n\s*\}/)?.[1] ?? "";
    const light = css.match(/:root\[data-theme="light"\]\s*\{([\s\S]*?)\n\s*\}/)?.[1] ?? "";
    const names = [...dark.matchAll(/(--[a-z0-9-]+):/g)].map((match) => match[1]);

    // Only colour tokens with their own value need a light one. Motion, radius and font tokens are
    // theme-independent, and an alias already follows whichever theme is active.
    // The `--dark-*` primitives are the dark theme's raw values, kept so always-dark surfaces can
    // restore them; the themed token that points at one is what the light theme must override.
    const aliases = new Set([...dark.matchAll(/(--[a-z0-9-]+):\s*var\(/g)].map((match) => match[1]));
    const themed = new Set([...dark.matchAll(/(--[a-z0-9-]+):\s*var\(--dark-/g)].map((match) => match[1]));
    const colours = names.filter((name) => !/^--(motion|mono|radius|font|dark-)/.test(name) && (!aliases.has(name) || themed.has(name)));

    expect(colours.length).toBeGreaterThan(8);
    // A colour token the light theme forgets keeps its dark value and silently fails contrast.
    for (const name of colours)
      expect(light, `${name} has no light value`).toContain(`${name}:`);
  });

  it("keeps every token the stylesheet uses declared", () => {
    const declared = new Set([...css.matchAll(/(--[a-z0-9-]+)\s*:/g)].map((match) => match[1]));
    const used = new Set([...css.matchAll(/var\((--[a-z0-9-]+)/g)].map((match) => match[1]));

    for (const name of used) expect(declared, `var(${name}) is never declared`).toContain(name);
  });

  it("uses one retail cover profile per platform instead of artwork-driven frames", () => {
    const canonical = canonicalPlatformIds();
    const backend = backendRetailProfiles();
    const frontend = stylesheetRetailProfiles();

    expect(canonical).toHaveLength(69);
    expect(new Set(canonical).size).toBe(canonical.length);
    expect([...backend.keys()].sort()).toEqual([...canonical].sort());
    expect(frontend.duplicates).toEqual([]);
    for (const platform of canonical)
      expect(frontend.profiles.get(platform), `${platform} has no backend/CSS ratio parity`).toBe(backend.get(platform));

    expect(css).toContain(':is(.cover, .retail-cover)[data-platform] { aspect-ratio: var(--platform-cover-ratio, 2 / 3); }');
    expect(css).toContain(".cover-art-backdrop");
    expect(css).not.toContain(".artwork-candidates .cover { width: 64px; height: 86px;");
    expect(css).toContain(".game-browser.grid.density-compact { grid-template-columns: repeat(2, minmax(0, 1fr)); }");
    expect(css).not.toContain("--artwork-cover-ratio");
  });

  it("keeps the game shelf compact enough to reach covers in a laptop first fold", () => {
    expect(css).toContain(".page-library .library-games-heading");
    expect(css).toContain(".page-library .collection-toolbar");
  });

  it("keeps text at a readable size", () => {
    // Labels of 7 to 10 pixels were unreadable on a phone and on a dense desktop screen alike.
    const sizes = [...css.matchAll(/font-size:\s*([\d.]+)px/g)].map((match) => Number(match[1]));
    expect(sizes.filter((size) => size < 11)).toEqual([]);
    // The shorthand sets a size too: "font: 700 9px/1 var(--mono)". The first guard missed it, and
    // the storage map and the navigation labels stayed at 7 to 10 pixels.
    const shorthand = [...css.matchAll(/font:\s*[^;{}]*?\b([\d.]+)px\s*\//g)].map((match) => Number(match[1]));
    expect(shorthand.length).toBeGreaterThan(20);
    expect(shorthand.filter((size) => size < 11)).toEqual([]);
    // A relative size below one shrinks whatever it inherits, so none may be used for text.
    const relative = [...css.matchAll(/font-size:\s*(0?\.\d+)(?:r?em)\b/g)].map((match) => Number(match[1]));
    expect(relative.filter((size) => size * 16 < 11)).toEqual([]);
    // <small> is "smaller" by default, which took the map heading's note down to 7.5 pixels.
    expect(css).toContain(".archive-atlas-map-heading small { font-size: 11px;");
  });

  it("shows the selection boxes on a touch screen only while games are being selected", () => {
    const touch = /@media \(hover: none\) \{([^@]*?)\n\}/.exec(css)?.[1] ?? "";
    expect(touch).toContain(".game-select { opacity: 0; pointer-events: none; }");
    expect(touch).toContain(".game-browser.is-selecting .game-select, .game-tile.is-selected .game-select { opacity: 1; pointer-events: auto; }");
  });

  it("keeps the Library heading a heading, without a photograph or a decorative label", () => {
    // ADR 0094: the shelf photograph and its "CATALOG / EVIDENCE / PLAY" label pushed the first cover
    // halfway down the screen. The label was generated text a screen reader could not skip.
    expect(css).toContain(".page-library .page-heading:before, .page-library .page-heading:after { content: none; display: none; }");
    expect(css).not.toContain("living-archive-shelves");
    expect(css).not.toContain("CATALOGUS / BEWIJS / SPELEN");
  });

  it("keeps archive evidence values readable instead of ellipsizing them on mobile", () => {
    expect(css).toContain(".archive-proof-strip b { overflow: visible; white-space: normal; text-overflow: clip;");
  });

  /**
   * Always-dark surfaces (the Home hero, the game hero, the account control) used to inherit the
   * light theme's ink. `.on-dark` restates every themed token with its dark value, so the guard
   * checks that no token the light theme overrides is left out, and that the dark ink it restores
   * clears WCAG AA on the dark ground.
   */
  it("restores every light-theme token to its dark value on always-dark surfaces", () => {
    const declarations = (block: string) => new Map([...block.matchAll(/--([\w-]+):\s*([^;]+);/g)].map((match) => [match[1], match[2].trim()]));
    const root = declarations(/:root\s*\{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "");
    const light = declarations(/:root\[data-theme="light"\]\s*\{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "");
    const onDark = declarations(/\.on-dark\s*\{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "");
    const missing = [...light.keys()].filter((token) => token !== "shadow" && !onDark.has(token));
    expect(missing).toEqual([]);
    for (const value of onDark.values())
      if (value.startsWith("var(--dark-")) expect(root.has(value.slice(6, -1))).toBe(true);

    const luminance = (value: string) => {
      const hex = value.length === 4 ? `#${[...value.slice(1)].map((digit) => digit + digit).join("")}` : value;
      const [r, g, b] = [1, 3, 5].map((offset) => parseInt(hex.slice(offset, offset + 2), 16) / 255)
        .map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
      return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    };
    const contrast = (a: string, b: string) => {
      const [high, low] = [luminance(a), luminance(b)].sort((x, y) => y - x);
      return (high + 0.05) / (low + 0.05);
    };
    for (const ink of ["dark-text", "dark-muted", "dark-accent-2", "dark-good", "dark-warn"])
      expect(contrast(root.get(ink)!, root.get("dark-surface")!)).toBeGreaterThanOrEqual(4.5);
    // The light sidebar badge is the danger colour with the surface as its ink.
    expect(contrast(light.get("danger")!, light.get("surface")!)).toBeGreaterThanOrEqual(4.5);
  });
});
