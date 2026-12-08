import { describe, expect, it } from "vitest";
import { directionalScore, selectDirectionalIndex, type FocusRect } from "./GamepadNavigation";

const rect = (left: number, top: number, width = 100, height = 60): FocusRect => ({
  left, top, width, height, right: left + width, bottom: top + height,
});

describe("controller spatial navigation", () => {
  it("rejects controls outside the requested direction", () => {
    expect(directionalScore(rect(100, 100), rect(0, 100), "right")).toBe(Number.POSITIVE_INFINITY);
    expect(directionalScore(rect(100, 100), rect(100, 0), "down")).toBe(Number.POSITIVE_INFINITY);
  });

  it("prefers the nearest control on the same visual row", () => {
    const current = rect(0, 0);
    const candidates = [rect(130, 10), rect(115, 160), rect(320, 0)];
    expect(selectDirectionalIndex(current, candidates, "right")).toBe(0);
  });

  it("selects the nearest card in a vertical grid move", () => {
    const current = rect(120, 0);
    const candidates = [rect(0, 100), rect(120, 100), rect(240, 100)];
    expect(selectDirectionalIndex(current, candidates, "down")).toBe(1);
  });
});
