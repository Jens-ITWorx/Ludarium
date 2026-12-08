import { describe, expect, it } from "vitest";
import { suggestDisplayTitle, unavailablePlatformCapability } from "./LibraryRepair";
import { nativePlatforms } from "../../api/nativePlayers";

describe("suggestDisplayTitle", () => {
  it("removes source extensions and conservative dump metadata", () => {
    expect(suggestDisplayTitle("Pokemon HeartGold (USA) (Rev 1).nds")).toBe("Pokemon HeartGold");
    expect(suggestDisplayTitle("Animal Crossing [01006F8002326000][v131072].xci")).toBe("Animal Crossing");
  });

  it("cleans separators and leading catalog ids without inventing a title", () => {
    expect(suggestDisplayTitle("00123456_Mario_Kart_8.iso")).toBe("Mario Kart 8");
  });

  it("preserves already curated titles", () => {
    expect(suggestDisplayTitle("The Legend of Zelda: Majora's Mask")).toBe("The Legend of Zelda: Majora's Mask");
  });

  it("recognizes native-player container formats", () => {
    expect(suggestDisplayTitle("Super Mario Galaxy (Europe) (En,Fr,De).wbfs")).toBe("Super Mario Galaxy");
    expect(suggestDisplayTitle("00040000001B5000_Metroid Samus Returns.3ds")).toBe("Metroid Samus Returns");
  });

  it("keeps unqualified native platforms visible with an exact player reason", () => {
    expect(unavailablePlatformCapability("3ds")).toMatchObject({
      available: false,
      state: "PlayerUnavailable",
      emulator: "Azahar",
    });
    expect(unavailablePlatformCapability("xbox360").message).toContain("not release-qualified");
    expect(unavailablePlatformCapability("unknown").emulator).toBe("No qualified player");
    // A platform an isolated player owns explains itself through that player's own capability.
    for (const platform of nativePlatforms)
      expect(unavailablePlatformCapability(platform).emulator).toBe("No qualified player");
  });
});
