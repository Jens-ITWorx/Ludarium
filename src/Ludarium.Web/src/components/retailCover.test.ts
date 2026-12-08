import { describe, expect, it } from "vitest";
import { normalizeCoverPlatform, selectCoverPlatform } from "./retailCover";

describe("retail cover platform evidence", () => {
  it("normalizes an explicit platform and omits empty evidence", () => {
    expect(normalizeCoverPlatform(" PSVita ")).toBe("psvita");
    expect(normalizeCoverPlatform("   ")).toBeUndefined();
    expect(normalizeCoverPlatform(null)).toBeUndefined();
  });

  it("uses one unique release platform but never guesses across releases", () => {
    expect(selectCoverPlatform(["PS5", "ps5", null])).toBe("ps5");
    expect(selectCoverPlatform(["windows", "ps5"])).toBeUndefined();
    expect(selectCoverPlatform([])).toBeUndefined();
    expect(selectCoverPlatform(["windows", "ps5"], "switch")).toBe("switch");
  });
});
