import { describe, expect, it } from "vitest";
import { platformName } from "./client";
import { nativePlatforms, nativePlayerFor, nativePlayerForReleases } from "./nativePlayers";

describe("native players", () => {
  it("runs Switch 2 games in Eglantine, apart from Switch games in Eden", () => {
    expect(nativePlayerFor("switch2")).toMatchObject({ key: "switch2", emulator: "Eglantine" });
    expect(nativePlayerFor("switch")).toMatchObject({ key: "switch", emulator: "Eden" });
    expect(nativePlatforms).toContain("switch2");
    expect(platformName("switch2")).toBe("Nintendo Switch 2");
  });

  it("refuses to guess when a game has both a Switch and a Switch 2 release", () => {
    expect(nativePlayerForReleases(["switch", "switch2"])).toBeUndefined();
    expect(nativePlayerForReleases(["switch2", "switch2"])).toMatchObject({ key: "switch2" });
  });
});
