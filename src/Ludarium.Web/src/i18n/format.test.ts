// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { countOf, formatDate, formatNumber, languageStorageKey, plural } from "./format";
import { translateText } from "./locale";

describe("interface-language formatting", () => {
  afterEach(() => localStorage.removeItem(languageStorageKey));

  it("formats numbers and dates in the chosen language, not the operating system's", () => {
    expect(formatNumber(1234.5)).toBe("1,234.5");
    expect(formatDate("2026-08-23T18:00:00Z", { dateStyle: "medium", timeZone: "UTC" })).toBe("23 Aug 2026");
    localStorage.setItem(languageStorageKey, "nl");
    expect(formatNumber(1234.5)).toBe("1.234,5");
    expect(formatDate("2026-08-23T18:00:00Z", { dateStyle: "medium", timeZone: "UTC" })).toBe("23 aug 2026");
  });

  it("chooses singular and plural forms with each language's plural rules", () => {
    expect(countOf(1, "file", "files")).toBe("1 file");
    expect(countOf(0, "file", "files")).toBe("0 files");
    expect(countOf(1200, "file", "files")).toBe("1,200 files");
    expect(plural(1, "bestand", "bestanden", "nl")).toBe("bestand");
    expect(plural(2, "bestand", "bestanden", "nl")).toBe("bestanden");
  });

  it("translates pluralised counts into correct Dutch, including grouped thousands", () => {
    expect(translateText("1 review record in 1 grouped cause.", "nl")).toBe("1 beoordelingsitem in 1 gegroepeerde oorzaak.");
    expect(translateText("1.200 review records in 3 grouped causes.", "nl")).toBe("1.200 beoordelingsitems in 3 gegroepeerde oorzaken.");
    expect(translateText("1 file was present before", "nl")).toBe("1 bestand was eerder aanwezig");
    expect(translateText("1 item needs attention", "nl")).toBe("1 item vraagt aandacht");
    expect(translateText("2 stored copies", "nl")).toBe("2 opgeslagen kopieën");
    expect(translateText("1 version", "nl")).toBe("1 versie");
    expect(translateText("3 versions", "nl")).toBe("3 versies");
    expect(translateText("1 version · file missing", "nl")).toBe("1 versie · bestand ontbreekt");
    expect(translateText("2 versions · file missing", "nl")).toBe("2 versies · bestand ontbreekt");
    expect(translateText("Cover artwork needs review", "nl")).toBe("Hoezen vragen een beoordeling");
    expect(translateText("Games need a playable source", "nl")).toBe("Games missen een speelbare bron");
    expect(translateText("25 of 288 supported games do not have one present, accepted source file", "nl"))
      .toBe("25 van 288 ondersteunde games hebben geen aanwezig, geaccepteerd bronbestand");
    expect(translateText("Select games", "nl")).toBe("Games selecteren");
    expect(translateText("Jump back in", "nl")).toBe("Verder spelen");
    expect(translateText("1 game ready to play", "nl")).toBe("1 game klaar om te spelen");
    expect(translateText("19 games ready to play", "nl")).toBe("19 games klaar om te spelen");
    expect(translateText("Stop selecting", "nl")).toBe("Stoppen met selecteren");
  });
});
