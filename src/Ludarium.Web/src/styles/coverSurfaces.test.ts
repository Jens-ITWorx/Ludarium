import { readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, expect, it } from "vitest";

const css = readFileSync(join(process.cwd(), "src/styles/app.css"), "utf8");

describe("secondary retail cover surfaces", () => {
  it("consumes the same platform matrix as the main shelf", () => {
    expect(css).toContain(":is(.cover, .retail-cover)[data-platform]");
    expect(css).toContain(".retail-cover[data-platform] img");
  });

  it("does not reintroduce fixed poster frames outside the main shelf", () => {
    expect(css).not.toMatch(/\.artwork-preview\s*\{[^}]*aspect-ratio:\s*2\s*\/\s*3/);
    expect(css).not.toMatch(/\.result-cover\s*\{[^}]*height:\s*52px/);
    expect(css).not.toMatch(/\.home-recent-cover\s*\{[^}]*height:\s*(?:64|70)px/);
    expect(css).not.toMatch(/\.wishlist-cover\s*\{[^}]*min-height:\s*(?:140|156)px/);
    expect(css).not.toMatch(/\.collection-game-list \.cover\s*\{[^}]*height:\s*86px/);
  });

  it("lets unprofiled artwork keep intrinsic geometry", () => {
    expect(css).toContain(".artwork-preview:not([data-platform]) img");
    expect(css).toContain(".result-cover:not([data-platform]) > img");
    expect(css).toContain(".wishlist-cover:not([data-platform]).has-artwork");
    expect(css).toContain(".home-recent-cover:not([data-platform]).has-artwork");
  });
});
