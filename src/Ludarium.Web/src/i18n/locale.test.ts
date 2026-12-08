// @vitest-environment happy-dom
import { createElement, Fragment, useState } from "react";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { languageStorageKey, translateText, useLocaleDocument } from "./locale";

function DynamicAttributeHarness() {
  const { setLanguage } = useLocaleDocument();
  const [label, setLabel] = useState("Search");
  return createElement(Fragment, null,
    createElement("button", { onClick: () => setLanguage("nl") }, "Dutch"),
    createElement("button", { onClick: () => setLabel("Search results") }, "Change"),
    createElement("span", { "aria-label": label }),
  );
}

function SourceValueHarness() {
  useLocaleDocument();
  return createElement(Fragment, null,
    createElement("span", { "data-l10n": "off" }, "Home"),
    createElement("span", null, "Home"),
  );
}

describe("locale", () => {
  afterEach(() => {
    cleanup();
    localStorage.removeItem(languageStorageKey);
  });
  it("translates stable interface text without changing English", () => {
    expect(translateText("Settings", "nl")).toBe("Instellingen");
    expect(translateText("Settings", "en")).toBe("Settings");
    expect(translateText("  Libraries protected  ", "nl")).toBe("  Bibliotheken beschermd  ");
  });

  it("covers both singular and plural attention counters", () => {
    expect(translateText("1 decision · 1 item shown", "nl")).toBe("1 beslissing · 1 item getoond");
    expect(translateText("2 decisions · 3 items shown", "nl")).toBe("2 beslissingen · 3 items getoond");
    expect(translateText("9.406 resolved · 47 shown", "nl")).toBe("9.406 opgelost · 47 getoond");
    expect(translateText("Unknown content", "nl")).toBe("Onbekende inhoud");
  });

  it("translates dynamic operational counts", () => {
    expect(translateText("0 decisions · 1 item shown", "nl")).toBe("0 beslissingen · 1 item getoond");
    expect(translateText("Quick scan due · 10d ago", "nl")).toBe("Snelle scan nodig · 10 d geleden");
    expect(translateText("Your libraries are online. The last scan was 11 days ago.", "nl")).toBe("Je bibliotheken zijn online. De laatste scan was 11 dagen geleden.");
    expect(translateText("7 more platforms", "nl")).toBe("7 andere platformen");
    expect(translateText("3 read-only libraries", "nl")).toBe("3 alleen-lezen bibliotheken");
    expect(translateText("1 day ago", "nl")).toBe("1 dag geleden");
  });

  it("covers composed Library summaries and known Attention evidence", () => {
    expect(translateText("on PlayStation Vita", "nl")).toBe("op PlayStation Vita");
    expect(translateText("0 ready to play on this page", "nl")).toBe("0 speelbaar op deze pagina");
    expect(translateText("Page 1 of 1", "nl")).toBe("Pagina 1 van 1");
    expect(translateText("1 item · Incomplete related file group", "nl")).toBe("1 item · Onvolledige groep met bijbehorende bestanden");
    expect(translateText("2.482 items · Unknown content", "nl")).toBe("2.482 items · Onbekende inhoud");
    expect(translateText("PS Vita/Review/* · Verify the companion files with a scan", "nl")).toBe("PS Vita/Review/* · Controleer de bijbehorende bestanden met een scan");
    expect(translateText("Unknown platform identification", "nl")).toBe("Onbekende platformidentificatie");
    expect(translateText("731 review records are consolidated into 76 exact grouped causes.", "nl"))
      .toBe("731 beoordelingsitems zijn samengevoegd tot 76 exacte gegroepeerde oorzaken.");
    expect(translateText("Page 1 of 10 · 500 grouped causes", "nl"))
      .toBe("Pagina 1 van 10 · 500 gegroepeerde oorzaken");
    expect(translateText("No matching items in the loaded prefix", "nl")).toBe("Geen overeenkomende items in de geladen deelverzameling");
    expect(translateText("Completed decisions will appear here as exact, safely reopenable groups.", "nl"))
      .toBe("Voltooide beslissingen verschijnen hier als exacte groepen die veilig kunnen worden heropend.");
    expect(translateText("Resolved without a single shared recorded note.", "nl"))
      .toBe("Opgelost zonder één gedeelde vastgelegde notitie.");
  });

  it("translates the complete game-detail surface while preserving game titles", () => {
    expect(translateText("1 stored version across PlayStation Vita.", "nl")).toBe("1 opgeslagen versie voor PlayStation Vita.");
    expect(translateText("Artwork: matched from Libretro box art", "nl")).toBe("Hoes: gekoppeld aan Libretro-hoesafbeeldingen");
    expect(translateText("Add Gravity Circuit to wishlist", "nl")).toBe("Gravity Circuit aan verlanglijst toevoegen");
    expect(translateText("View details for Gravity Circuit", "nl")).toBe("Details van Gravity Circuit bekijken");
    expect(translateText("Rich metadata has not been cached yet. File and release information remains fully available offline.", "nl"))
      .toBe("Uitgebreide metadata is nog niet lokaal opgeslagen. Bestands- en versiegegevens blijven volledig offline beschikbaar.");
    expect(translateText("Your saves, with an evidence trail", "nl")).toBe("Je saves, met een controleerbaar bewijsspoor");
    expect(translateText("Inspect missing bundle members before resolving.", "nl")).toBe("Controleer ontbrekende bundelonderdelen vóór je het item oplost.");
    expect(translateText("ISOLATED PLAYER REQUIRED", "nl")).toBe("GEÏSOLEERDE SPELER VEREIST");
    expect(translateText("Open the PSP player in its own tab", "nl")).toBe("Open de PSP-speler in een eigen tabblad");
    expect(translateText("PPSSPP uses threaded WebAssembly, which browsers only enable in an isolated top-level page. Your read-only game and Ludarium save data stay protected.", "nl"))
      .toBe("PPSSPP gebruikt WebAssembly-threads, die browsers alleen op een geïsoleerde hoofdpagina inschakelen. Je alleen-lezen game en Ludarium-savegegevens blijven beschermd.");
    expect(translateText("Open PSP player", "nl")).toBe("PSP-speler openen");
  });

  it("covers the Archive Atlas interface", () => {
    expect(translateText("ARCHIVE TOPOLOGY", "nl")).toBe("ARCHIEFTOPOLOGIE");
    expect(translateText("WEIGHTED BY STORED DATA", "nl")).toBe("GEWOGEN OP OPGESLAGEN DATA");
    expect(translateText("Archive share", "nl")).toBe("Aandeel bibliotheek");
    expect(translateText("Open this shelf", "nl")).toBe("Deze plank openen");
    expect(translateText("Your platforms", "nl")).toBe("Jouw platformen");
    expect(translateText("Select a platform to browse only the games filed in that collection.", "nl"))
      .toBe("Selecteer een platform om alleen de games in die collectie te bekijken.");
    expect(translateText("Browse games", "nl")).toBe("Games bekijken");
    expect(translateText("Desktop library", "nl")).toBe("Desktopbibliotheek");
  });

  it("translates dynamic scan and job state without touching source names", () => {
    expect(translateText("Quick · Completed", "nl")).toBe("Snel · Voltooid");
    expect(translateText("14 of 20 items", "nl")).toBe("14 van 20 items");
    expect(translateText("Attempt 2 of 3 · 5m 32s", "nl")).toBe("Poging 2 van 3 · 5m 32s");
    expect(translateText("0 of 4 present files have a cryptographic identity.", "nl")).toBe("0 van 4 aanwezige bestanden hebben een cryptografische identiteit.");
  });

  it("leaves titles and paths outside the interface dictionary untouched", () => {
    expect(translateText("Animal Crossing: New Horizons", "nl")).toBe("Animal Crossing: New Horizons");
    expect(translateText("/library/games/Nintendo Switch", "nl")).toBe("/library/games/Nintendo Switch");
  });

  it("honours semantic opt-outs when source data equals an interface token", async () => {
    localStorage.setItem(languageStorageKey, "nl");
    render(createElement(SourceValueHarness));

    await waitFor(() => expect(screen.getByText("Start")).toBeInTheDocument());
    expect(screen.getByText("Home")).toHaveAttribute("data-l10n", "off");
  });

  it("retranslates dynamic accessible attributes", async () => {
    render(createElement(DynamicAttributeHarness));
    fireEvent.click(screen.getByRole("button", { name: "Dutch" }));
    await waitFor(() => expect(screen.getByLabelText("Zoeken")).toBeInTheDocument());

    fireEvent.click(screen.getByRole("button", { name: "Change" }));
    await waitFor(() => expect(screen.getByLabelText("Zoekresultaten")).toBeInTheDocument());
  });
});
