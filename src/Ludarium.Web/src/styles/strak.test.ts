import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const read = (path: string) => readFileSync(join(process.cwd(), path), "utf8");
const strak = read("src/styles/strak.css");
const index = read("src/styles/index.css");
const main = read("src/main.tsx");
// Comments explain what was removed and may name it; only declarations count.
const declarations = strak.replace(/\/\*[\s\S]*?\*\//g, "");

describe("strak layer (ADR 0096)", () => {
  it("is loaded after the older stylesheet, which sits in a lower cascade layer", () => {
    expect(main).toContain('import "./styles/index.css";');
    expect(main).not.toContain('import "./styles/app.css";');
    const legacy = index.indexOf('@import "./app.css" layer(legacy);');
    const layer = index.indexOf('@import "./strak.css";');
    expect(legacy).toBeGreaterThanOrEqual(0);
    expect(layer).toBeGreaterThan(legacy);
  });

  it("adds no gradient, blur, glow or tracked capitals of its own", () => {
    expect(declarations).not.toMatch(/gradient\(/);
    expect(declarations).not.toMatch(/backdrop-filter:(?!\s*none)/);
    expect(declarations).not.toMatch(/text-shadow:(?!\s*none)/);
    expect(declarations).not.toMatch(/text-transform:\s*uppercase/);
  });

  it("keeps corners on the 2, 3 and 4 px scale", () => {
    for (const [, value] of declarations.matchAll(/border-radius:\s*([^;]+);/g))
      expect(value.trim()).toMatch(/^(0|var\(--radius(-control|-sm)?\))( (0|var\(--radius(-control|-sm)?\)))*$/);
  });

  it("lines the Home shelf up on one cover height, so a wide box leaves no gap above it", () => {
    const rule = (selector: string) => {
      const start = declarations.indexOf(`${selector} {`);
      expect(start, selector).toBeGreaterThanOrEqual(0);
      return declarations.slice(start, declarations.indexOf("}", start));
    };
    const cover = rule(".home-shelf-cover.artwork-preview.has-artwork");
    expect(cover).not.toMatch(/aspect-ratio/);
    expect(cover).toMatch(/height:\s*var\(--shelf-cover-height\)/);
    expect(rule(".home-shelf-cover.artwork-preview.has-artwork img")).toMatch(/width:\s*auto/);
  });

  it("sets a game's description as readable prose, not as a small detail value", () => {
    const start = declarations.indexOf(".detail-row.detail-description small {");
    expect(start).toBeGreaterThanOrEqual(0);
    const rule = declarations.slice(start, declarations.indexOf("}", start));
    expect(Number(/font-size:\s*(\d+)px/.exec(rule)?.[1])).toBeGreaterThanOrEqual(14);
    expect(Number(/max-width:\s*(\d+)ch/.exec(rule)?.[1])).toBeLessThanOrEqual(75);
    expect(rule).toMatch(/line-height:\s*1\.[5-7]/);
  });

  it("casts a shadow only from what floats over the page", () => {
    const shadows = [...declarations.matchAll(/box-shadow:\s*([^;]+);/g)].map(([, value]) => value.trim());
    for (const value of shadows) expect(value).toMatch(/^(none|var\(--shadow-float\)|inset 2px 0 var\(--(accent|good|warn)\))$/);
  });
});
