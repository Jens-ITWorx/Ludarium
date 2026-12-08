import { describe, expect, it } from "vitest";
import { attentionHeadline, lastPlayedLabel } from "./Home";

describe("attentionHeadline", () => {
  it("uses singular grammar for numeric and serialized counts", () => {
    expect(attentionHeadline(1)).toBe("1 item needs attention");
    expect(attentionHeadline("1")).toBe("1 item needs attention");
  });

  it("uses plural grammar for zero and multiple items", () => {
    expect(attentionHeadline(0)).toBe("0 items need attention");
    expect(attentionHeadline(2)).toBe("2 items need attention");
  });
});

describe("lastPlayedLabel", () => {
  const now = Date.parse("2026-08-12T12:00:00Z");

  it("keeps recent sessions human readable", () => {
    expect(lastPlayedLabel("2026-08-12T11:58:00Z", now)).toBe("Just played");
    expect(lastPlayedLabel("2026-08-12T11:30:00Z", now)).toBe("30 minutes ago");
    expect(lastPlayedLabel("2026-08-12T10:00:00Z", now)).toBe("2 hours ago");
    expect(lastPlayedLabel("2026-08-11T12:00:00Z", now)).toBe("1 day ago");
  });
});
