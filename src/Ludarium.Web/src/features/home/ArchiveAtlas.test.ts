import { describe, expect, it } from "vitest";
import type { PlatformSummary } from "../../api/types";
import { buildArchiveAtlas } from "./ArchiveAtlas";

const platforms: PlatformSummary[] = [
  ["switch", 730, 7300, 73],
  ["nds", 670, 6200, 67],
  ["windows", 410, 12200, 41],
  ["ps5", 280, 9900, 28],
  ["psx", 210, 3200, 21],
  ["n64", 180, 1200, 18],
  ["snes", 160, 800, 16],
  ["gb", 140, 400, 14],
].map(([platform, artifacts, size, games]) => ({
  platform: String(platform),
  artifacts: Number(artifacts),
  bytes: Number(size),
  games: Number(games),
}));

describe("Archive Atlas layout", () => {
  it("keeps the largest platforms distinct and groups the long tail", () => {
    const tiles = buildArchiveAtlas(platforms);
    // Four regions and the rest together: a fifth or sixth platform got a tile too small to name.
    expect(tiles).toHaveLength(5);
    expect(tiles.some((tile) => tile.platform === "windows")).toBe(true);
    expect(tiles.find((tile) => tile.aggregate)).toMatchObject({ games: 69, bytes: 5600 });
  });

  it("produces bounded proportional regions that fill the map", () => {
    const tiles = buildArchiveAtlas(platforms);
    expect(tiles.every((tile) => tile.left >= 0 && tile.top >= 0 && tile.width > 0 && tile.height > 0)).toBe(true);
    expect(tiles.every((tile) => tile.left + tile.width <= 100.0001 && tile.top + tile.height <= 100.0001)).toBe(true);
    const area = tiles.reduce((sum, tile) => sum + tile.width * tile.height, 0);
    expect(area).toBeCloseTo(10_000, 4);
  });
});
