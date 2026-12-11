// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Route } from "../../app/routes";
import { languageStorageKey, useLocaleDocument } from "../../i18n/locale";
import { LibraryWorkspace } from "./LibraryWorkspace";

const { apiMock, apiBlobMock } = vi.hoisted(() => ({ apiMock: vi.fn(), apiBlobMock: vi.fn() }));

vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => options === undefined ? apiMock(path) : apiMock(path, options),
  apiBlob: (path: string, signal?: AbortSignal) => apiBlobMock(path, signal),
  apiDownload: vi.fn(),
  apiUpload: vi.fn(),
  bytes: () => "1 B",
  platformName: (platform: string) =>
    ({ ps5: "PlayStation 5", psvita: "PlayStation Vita", windows: "Windows PC" })[platform] ?? platform,
}));

const route = (filter?: string, id?: string): Route => ({
  page: "Library",
  section: "games",
  filter,
  id,
});
function LocalizedLibraryWorkspace({ currentRoute }: { currentRoute: Route }) {
  useLocaleDocument();
  return <LibraryWorkspace route={currentRoute} />;
}

describe("LibraryWorkspace route synchronization", () => {
  afterEach(() => {
    cleanup();
    localStorage.removeItem(languageStorageKey);
    history.replaceState(null, "", "#Library?view=games");
  });
  beforeEach(() => {
    apiBlobMock.mockReset().mockResolvedValue(undefined);
    apiMock.mockReset().mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) {
        const platform = new URLSearchParams(path.split("?")[1]).get("platform");
        return Promise.resolve({
          items: [],
          page: 1,
          pageSize: 48,
          total: platform === "ps5" ? 28 : 371,
        });
      }
      if (path === "/platforms") {
        return Promise.resolve([
          { platform: "ps5", games: 28, artifacts: 2657, bytes: 1 },
          { platform: "windows", games: 41, artifacts: 816, bytes: 1 },
        ]);
      }
      if (path === "/releases" || path.startsWith("/releases?")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({ switch: { configured: false, url: null, emulator: "Eden", prodKeysConfigured: false, titleKeysConfigured: false, sourceLibraryReadOnly: true, exactGameLaunch: false, message: "Not configured" } });
      throw new Error(`Unexpected API request: ${path}`);
    });
  });

  it("marks the games workspace for the compact first-fold composition", () => {
    render(<LibraryWorkspace route={route()} />);

    expect(screen.getByRole("heading", { name: "Library" }).closest("header")).toHaveClass("library-games-heading");
  });

  it("translates the composed result summary and compact navigation in the rendered workspace", async () => {
    localStorage.setItem(languageStorageKey, "nl");
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path === "/platforms") return Promise.resolve([{ platform: "psvita", games: 8, artifacts: 8, bytes: 1 }]);
      if (path === "/games?page=1&pageSize=1") return Promise.resolve({ items: [], page: 1, pageSize: 1, total: 8 });
      if (path.startsWith("/games?")) return Promise.resolve({
        items: [{ id: "vita-1", title: "Gravity Circuit", createdAt: "2026-01-01", version: 1, origin: "Scan" }],
        page: 1,
        pageSize: 48,
        total: 8,
      });
      if (path.startsWith("/releases?")) return Promise.resolve([{ id: "release-vita-1", gameId: "vita-1", title: "Gravity Circuit", platform: "psvita" }]);
      if (path.startsWith("/games/play-capabilities") || path.startsWith("/games/switch-play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LocalizedLibraryWorkspace currentRoute={route("psvita")} />);

    await waitFor(() => expect(document.querySelector(".library-results-summary")).toHaveTextContent("8 games op PlayStation Vita"));
    expect(document.querySelector(".library-results-summary")).toHaveTextContent("0 speelbaar op deze pagina");
    expect(document.querySelector(".library-results-summary")).toHaveTextContent("Pagina 1 van 1");
    expect(screen.getAllByText("Collecties").length).toBeGreaterThan(0);
    expect(screen.getAllByText("Bestanden").length).toBeGreaterThan(0);
  });

  it("fails a malformed game detail response closed instead of crashing the workspace", async () => {
    const gameId = "99999999-9999-9999-9999-999999999999";
    apiMock.mockImplementation((path: string) => {
      if (path === `/games/${gameId}`) return Promise.resolve([]);
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path.startsWith("/releases") || path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route(undefined, gameId)} />);

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Game details could not be opened.");
    expect(alert).toHaveTextContent("The catalog returned an invalid game record.");
    expect(screen.getByRole("heading", { name: "Library" })).toBeInTheDocument();
  });

  it("requests the retail cover for the active platform instead of another release", async () => {
    const intersectionObserver = globalThis.IntersectionObserver;
    vi.stubGlobal("IntersectionObserver", undefined);
    const game = { id: "11111111-1111-1111-1111-111111111111", title: "Shared title", createdAt: "2026-01-01", version: 1, origin: "Scan" };
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path === "/platforms") return Promise.resolve([{ platform: "ps5", games: 1, artifacts: 1, bytes: 1 }]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [game], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases?")) return Promise.resolve([
        { id: "r1", gameId: game.id, title: game.title, platform: "windows", region: null, revision: null, version: 1, origin: "Scan" },
        { id: "r2", gameId: game.id, title: game.title, platform: "ps5", region: null, revision: null, version: 1, origin: "Scan" },
      ]);
      if (path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    const view = render(<LibraryWorkspace route={route("ps5")} />);

    await screen.findByRole("button", { name: "View details for Shared title" });
    await waitFor(() => expect(apiBlobMock).toHaveBeenCalledWith(
      `/games/${game.id}/artwork?platform=ps5`, expect.anything()));
    apiBlobMock.mockClear();
    view.rerender(<LibraryWorkspace route={route()} />);
    await screen.findByText("Windows PC · PlayStation 5");
    expect(screen.getByRole("button", { name: "View details for Shared title" }).querySelector(".cover"))
      .not.toHaveAttribute("data-platform");
    await waitFor(() => expect(apiBlobMock).toHaveBeenCalledWith(`/games/${game.id}/artwork`, expect.anything()));
    expect(apiBlobMock).not.toHaveBeenCalledWith(`/games/${game.id}/artwork?platform=windows`, expect.anything());
    vi.stubGlobal("IntersectionObserver", intersectionObserver);
  });

  it("uses bulk release evidence for collection covers without guessing across platforms", async () => {
    const intersectionObserver = globalThis.IntersectionObserver;
    vi.stubGlobal("IntersectionObserver", undefined);
    const collectionId = "11111111-2222-3333-4444-555555555555";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections") return Promise.resolve([{
        id: collectionId,
        name: "Hand-picked",
        description: null,
        kind: "Static",
        rule: null,
        pinned: false,
        createdAt: "2026-01-01",
        updatedAt: "2026-01-01",
        version: 1,
        gameCount: 2,
      }]);
      if (path === `/collections/${collectionId}/games?page=1&pageSize=100`) return Promise.resolve({
        items: [
          { id: "game-vita", title: "Vita fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" },
          { id: "game-mixed", title: "Mixed fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" },
        ],
        page: 1,
        pageSize: 100,
        total: 2,
      });
      if (path === "/releases?ids=game-vita,game-mixed") return Promise.resolve([
        { id: "r-vita", gameId: "game-vita", title: "Vita fixture", platform: "psvita" },
        { id: "r-pc", gameId: "game-mixed", title: "Mixed fixture", platform: "windows" },
        { id: "r-ps5", gameId: "game-mixed", title: "Mixed fixture", platform: "ps5" },
      ]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={{ page: "Library", section: "collections" }} />);

    const vita = (await screen.findByText("Vita fixture")).closest("article");
    const mixed = screen.getByText("Mixed fixture").closest("article");
    expect(vita?.querySelector(".collection-cover")).toHaveAttribute("data-platform", "psvita");
    expect(mixed?.querySelector(".collection-cover")).not.toHaveAttribute("data-platform");
    await waitFor(() => {
      expect(apiBlobMock).toHaveBeenCalledWith("/games/game-vita/artwork?platform=psvita", expect.anything());
      expect(apiBlobMock).toHaveBeenCalledWith("/games/game-mixed/artwork", expect.anything());
    });
    vi.stubGlobal("IntersectionObserver", intersectionObserver);
  });

  it("counts the catalog once in the platform rail", async () => {
    // The rail added up the per-platform counts, which counts a game released on two platforms twice
    // and leaves out a game with no platform, so it disagreed with the result summary underneath it.
    apiMock.mockImplementation((path: string) => {
      if (path === "/platforms")
        return Promise.resolve([
          { platform: "ps5", games: 28, artifacts: 2657, bytes: 1 },
          { platform: "windows", games: 41, artifacts: 816, bytes: 1 },
        ]);
      if (path === "/games?page=1&pageSize=1")
        return Promise.resolve({ items: [], page: 1, pageSize: 1, total: 55 });
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 55 });
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/releases") || path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    render(<LibraryWorkspace route={route()} />);

    const rail = await screen.findByRole("link", { name: /All games/ });
    expect(within(rail).getByText("55 titles")).toBeInTheDocument();
    expect(within(rail).queryByText("69 titles")).not.toBeInTheDocument();
  });

  it("keeps the game details one tab set with one selected tab", async () => {
    const gameId = "44444444-4444-4444-4444-444444444444";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Tabbed Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path === `/games/${gameId}`) return Promise.resolve({ id: gameId, title: "Tabbed Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" });
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path === `/games/${gameId}/user-state`) return Promise.resolve({ gameId, favorite: false, status: "None", rating: null, difficulty: null, completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null, updatedAt: "2026-01-01", version: 1 });
      if (path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/play-capability`)) return Promise.resolve({ gameId, available: false, state: "MissingRom", message: "No qualified copy.", platform: null, emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    render(<LibraryWorkspace route={{ page: "Library", section: "games", id: gameId }} />);

    const tablist = await screen.findByRole("tablist", { name: "Game details" });
    // Two tablists sharing one selection left the primary group with nothing selected.
    expect(screen.getAllByRole("tablist")).toHaveLength(1);
    expect(within(tablist).getAllByRole("tab", { selected: true })).toHaveLength(1);

    const panel = screen.getByRole("tabpanel");
    expect(panel).toHaveAttribute("aria-labelledby", "detail-tab-overview");

    fireEvent.click(screen.getByRole("button", { name: "More details" }));
    fireEvent.click(within(tablist).getByRole("tab", { name: "Artwork" }));
    expect(within(tablist).getAllByRole("tab", { selected: true })).toHaveLength(1);
    expect(screen.getByRole("tabpanel")).toHaveAttribute("aria-labelledby", "detail-tab-artwork");

    // Arrow keys move between tabs, as the tab pattern expects.
    fireEvent.keyDown(tablist, { key: "Home" });
    expect(within(tablist).getByRole("tab", { name: "Overview", selected: true })).toBeInTheDocument();
  });

  it("applies one change to every selected game", async () => {
    const first = "aaaaaaaa-0000-0000-0000-000000000001";
    const second = "aaaaaaaa-0000-0000-0000-000000000002";
    const writes: string[] = [];
    apiMock.mockImplementation((path: string, options?: { method?: string }) => {
      if (options?.method === "PUT" || options?.method === "POST") { writes.push(path); return Promise.resolve({}); }
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({
        items: [
          { id: first, title: "Alpha", createdAt: "2026-01-01", version: 1, origin: "Scan" },
          { id: second, title: "Bravo", createdAt: "2026-01-01", version: 1, origin: "Scan" },
        ],
        page: 1, pageSize: 48, total: 2,
      });
      if (path.endsWith("/state")) return Promise.resolve({
        gameId: first, favorite: false, status: "None", rating: null, difficulty: null,
        completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null,
        updatedAt: "2026-01-01", version: 3,
      });
      if (path.startsWith("/releases") || path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    render(<LibraryWorkspace route={route()} />);

    // Tagging, collecting and setting a status could only ever be done one game at a time.
    fireEvent.click(await screen.findByRole("checkbox", { name: "Select Alpha" }));
    fireEvent.click(screen.getByRole("checkbox", { name: "Select Bravo" }));
    const bar = screen.getByRole("group", { name: "2 selected games" });

    fireEvent.click(within(bar).getByRole("button", { name: "Favourite" }));

    await waitFor(() => expect(writes.filter((path) => path.endsWith("/state"))).toHaveLength(2));
    expect(writes).toContain(`/games/${first}/state`);
    expect(writes).toContain(`/games/${second}/state`);
    expect(await screen.findByText(/Favourite applied to 2 games/)).toBeInTheDocument();
  });

  it("offers selecting as a mode, so a touch screen shows the boxes only while it is on", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({
        items: [{ id: "cccccccc-0000-0000-0000-000000000001", title: "Alpha", createdAt: "2026-01-01", version: 1, origin: "Scan" }],
        page: 1, pageSize: 48, total: 1,
      });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    const { container } = render(<LibraryWorkspace route={route()} />);
    await screen.findByRole("checkbox", { name: "Select Alpha" });
    const browser = container.querySelector(".game-browser")!;
    expect(browser).not.toHaveClass("is-selecting");

    fireEvent.click(screen.getByRole("button", { name: "Select games" }));
    expect(browser).toHaveClass("is-selecting");

    // Stopping also drops what was selected: boxes that are hidden again must not stay ticked.
    fireEvent.click(screen.getByRole("checkbox", { name: "Select Alpha" }));
    fireEvent.click(screen.getByRole("button", { name: "Stop selecting" }));
    expect(browser).not.toHaveClass("is-selecting");
    expect(screen.getByRole("checkbox", { name: "Select Alpha" })).not.toBeChecked();
  });

  it("opens with only playable games when the route asks for it", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });
    render(<LibraryWorkspace route={{ ...route(), playable: true }} />);
    await waitFor(() => expect(apiMock.mock.calls.some(([path]) => String(path).startsWith("/games?") && String(path).includes("playable=true"))).toBe(true));
    // The active-filter chip says the shelf is narrowed, so it can be cleared.
    expect(screen.getByLabelText("Active filters")).toHaveTextContent("Playable copy");
  });

  it("uses the same words for the Library tabs on a narrow screen", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });
    const { container } = render(<LibraryWorkspace route={route()} />);
    await waitFor(() => expect(container.querySelectorAll(".tab-label-short").length).toBeGreaterThan(0));
    // "Sets" and "PC" named things the rest of the app calls collections and Windows installers.
    expect([...container.querySelectorAll(".tab-label-short")].map((label) => label.textContent))
      .toEqual(["Games", "Collections", "Platforms", "Windows", "Files"]);
  });

  it("says that the file is missing instead of counting it as a stored copy", async () => {
    const gameId = "dddddddd-0000-0000-0000-000000000001";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Gone Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path === `/games/${gameId}`) return Promise.resolve({ id: gameId, title: "Gone Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "eeeeeeee-0000-0000-0000-000000000001", gameId, title: "Gone Fixture", platform: "nds", region: null, revision: null, version: 1, origin: "Scan" }]);
      if (path === `/games/${gameId}/user-state`) return Promise.resolve({ gameId, favorite: false, status: "None", rating: null, difficulty: null, completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null, updatedAt: "2026-01-01", version: 1 });
      if (path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/play-capability`)) return Promise.resolve({ gameId, available: false, state: "MissingRom", message: "No present ROM is linked to this game.", platform: "nds", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    render(<LibraryWorkspace route={{ page: "Library", section: "games", id: gameId }} />);

    const proof = await screen.findByLabelText("Archive evidence summary");
    expect(within(proof).getByText("1 version · file missing")).toBeInTheDocument();
    expect(within(proof).queryByText(/stored cop/)).not.toBeInTheDocument();
  });

  it("does not call a game without any version a missing file", async () => {
    const gameId = "dddddddd-0000-0000-0000-000000000002";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Manual Fixture", createdAt: "2026-01-01", version: 1, origin: "Manual" }], page: 1, pageSize: 48, total: 1 });
      if (path === `/games/${gameId}`) return Promise.resolve({ id: gameId, title: "Manual Fixture", createdAt: "2026-01-01", version: 1, origin: "Manual" });
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/play-capability`)) return Promise.resolve({ gameId, available: false, state: "MissingRom", message: "No present ROM is linked to this game.", platform: null, emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });
    render(<LibraryWorkspace route={{ page: "Library", section: "games", id: gameId }} />);
    const proof = await screen.findByLabelText("Archive evidence summary");
    // A game added by hand has no version at all; "0 versions · file missing" claimed a file had gone.
    expect(within(proof).queryByText(/file missing/)).not.toBeInTheDocument();
    expect(within(proof).getByText("0 stored copies")).toBeInTheDocument();
  });

  it("reports the games a bulk change could not touch", async () => {
    const first = "bbbbbbbb-0000-0000-0000-000000000001";
    apiMock.mockImplementation((path: string, options?: { method?: string }) => {
      if (options?.method === "PUT") return Promise.reject(new Error("Version conflict"));
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({
        items: [{ id: first, title: "Alpha", createdAt: "2026-01-01", version: 1, origin: "Scan" }],
        page: 1, pageSize: 48, total: 1,
      });
      if (path.endsWith("/state")) return Promise.resolve({
        gameId: first, favorite: false, status: "None", rating: null, difficulty: null,
        completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null,
        updatedAt: "2026-01-01", version: 3,
      });
      if (path.startsWith("/releases") || path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      return Promise.resolve([]);
    });

    render(<LibraryWorkspace route={route()} />);
    fireEvent.click(await screen.findByRole("checkbox", { name: "Select Alpha" }));
    fireEvent.click(within(screen.getByRole("group", { name: "1 selected games" })).getByRole("button", { name: "Favourite" }));

    // A game that changed underneath is named, not silently overwritten.
    expect(await screen.findByText(/Unchanged: Alpha/)).toBeInTheDocument();
  });

  it("asks the catalog for every filter instead of reordering the page it holds", async () => {
    const requests: string[] = [];
    apiMock.mockImplementation((path: string) => {
      if (path.startsWith("/games?")) requests.push(path);
      if (path === "/collections") return Promise.resolve([{ id: "collection-1", name: "Weekend picks", kind: "Static", pinned: false, gameCount: 2, version: 1 }]);
      if (path === "/tags") return Promise.resolve([{ name: "Co-op", normalizedName: "co-op", gameCount: 3 }]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route()} />);
    await waitFor(() => expect(requests.length).toBeGreaterThan(0));

    fireEvent.change(await screen.findByLabelText("Sort"), { target: { value: "played" } });
    await waitFor(() => expect(requests.at(-1)).toContain("sort=played"));

    fireEvent.change(screen.getByLabelText("Play status"), { target: { value: "Playing" } });
    await waitFor(() => expect(requests.at(-1)).toContain("status=Playing"));

    fireEvent.change(screen.getByLabelText("Rating"), { target: { value: "4" } });
    await waitFor(() => expect(requests.at(-1)).toContain("minimumRating=4"));

    fireEvent.click(screen.getByRole("button", { name: "Favourites" }));
    await waitFor(() => expect(requests.at(-1)).toContain("favorite=true"));

    fireEvent.click(screen.getByRole("button", { name: "Playable copy" }));
    await waitFor(() => expect(requests.at(-1)).toContain("playable=true"));

    fireEvent.change(await screen.findByLabelText("Collection"), { target: { value: "collection-1" } });
    await waitFor(() => expect(requests.at(-1)).toContain("collectionId=collection-1"));

    fireEvent.change(screen.getByLabelText("Tag"), { target: { value: "co-op" } });
    await waitFor(() => expect(requests.at(-1)).toContain("tag=co-op"));

    // One reset returns the browser to the whole catalog.
    fireEvent.click(screen.getByRole("button", { name: "Reset filters" }));
    await waitFor(() => {
      const last = requests.at(-1)!;
      expect(last).toContain("sort=title");
      expect(last).not.toContain("favorite=");
      expect(last).not.toContain("playable=");
      expect(last).not.toContain("status=");
    });
  });

  it("fetches releases only for the games it shows", async () => {
    const releaseRequests: string[] = [];
    apiMock.mockImplementation((path: string) => {
      if (path.startsWith("/releases")) { releaseRequests.push(path); return Promise.resolve([]); }
      if (path === "/collections" || path === "/tags" || path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({
        items: [{ id: "aaaaaaaa-1111-1111-1111-111111111111", title: "Alpha", createdAt: "2026-01-01", version: 1, origin: "Scan" }],
        page: 1, pageSize: 48, total: 500,
      });
      if (path.startsWith("/games/play-capabilities")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route()} />);

    // The whole catalog used to be loaded on every search, page and filter change.
    await waitFor(() => expect(releaseRequests.length).toBeGreaterThan(0));
    expect(releaseRequests.every((path) => path.startsWith("/releases?ids="))).toBe(true);
    expect(releaseRequests.at(-1)).toBe("/releases?ids=aaaaaaaa-1111-1111-1111-111111111111");
  });

  it("applies a platform deep link when an already mounted library route changes", async () => {
    const view = render(<LibraryWorkspace route={route()} />);
    await waitFor(() => expect(screen.getByLabelText("Platform")).toHaveValue("all"));

    view.rerender(<LibraryWorkspace route={route("ps5")} />);

    await waitFor(() => {
      expect(screen.getByLabelText("Platform")).toHaveValue("ps5");
      expect(screen.getByText("games on PlayStation 5")).toBeInTheDocument();
    });
    expect(apiMock).toHaveBeenCalledWith(expect.stringContaining("platform=ps5"), expect.objectContaining({ signal: expect.any(AbortSignal) }));
  });

  it("offers a direct way back when an active library filter has no games", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/platforms" || path.startsWith("/releases")) return Promise.resolve([]);
      if (path === "/system/remote-players") return Promise.resolve({ switch: { configured: false, url: null, emulator: "Eden", prodKeysConfigured: false, titleKeysConfigured: false, sourceLibraryReadOnly: true, exactGameLaunch: false, message: "Not configured" } });
      throw new Error(`Unexpected API request: ${path}`);
    });
    render(<LibraryWorkspace route={route("ps5")} />);
    expect(await screen.findByText("No games match these filters")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Clear filters" })).toBeInTheDocument();
  });

  it("clears a playable-only empty result without opening the game editor", async () => {
    const defaults = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) => path.includes("playable=true")
      ? Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 })
      : defaults(path, options));
    render(<LibraryWorkspace route={{ ...route(), playable: true }} />);
    fireEvent.click(await screen.findByRole("button", { name: "Clear filters" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Playable copy" })).toHaveAttribute("aria-pressed", "false"));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(apiMock).toHaveBeenCalledWith("/games?page=1&pageSize=48&sort=title", expect.anything());
  });

  it("opens an exact deep-linked game even when it is outside the current page", async () => {
    const gameId = "99999999-9999-9999-9999-999999999999";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 539 });
      if (path === `/games/${gameId}`) return Promise.resolve({ id: gameId, title: "Outside Page Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" });
      if (path === "/platforms" || path.startsWith("/releases") || path === "/collections" || path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data") || path.includes("/artwork-candidates")) return Promise.resolve([]);
      if (path === `/releases?gameId=${gameId}`) return Promise.resolve([]);
      if (path.includes("/artwork-info")) return Promise.resolve({ source: "Placeholder" });
      if (path.endsWith("/state")) return Promise.resolve({ gameId, favorite: false, status: "None", rating: null, difficulty: null, completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null, updatedAt: "2026-01-01", version: 1 });
      if (path.endsWith("/achievements")) return Promise.resolve(undefined);
      if (path.endsWith("/play-capability")) return Promise.resolve({ gameId, available: false, state: "MissingRom", message: "No qualified copy.", platform: null, emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path.endsWith("/switch-play-capability")) return Promise.resolve({ gameId, available: false, state: "UnsupportedPlatform", message: "Not a Switch game.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01" });
      if (path === "/system/remote-players") return Promise.resolve({ switch: { configured: false, url: null, emulator: "Eden", prodKeysConfigured: false, titleKeysConfigured: false, sourceLibraryReadOnly: true, exactGameLaunch: false, message: "Not configured" } });
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route(undefined, gameId)} />);

    expect(await screen.findByRole("dialog", { name: "Outside Page Fixture" })).toBeInTheDocument();
    expect(apiMock).toHaveBeenCalledWith(`/games/${gameId}`, expect.objectContaining({ signal: expect.any(AbortSignal) }));
  });

  it("returns focus to the game's card when deep-linked details close", async () => {
    const gameId = "77777777-7777-7777-7777-777777777777";
    const game = { id: gameId, title: "Focus Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" };
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [game], page: 1, pageSize: 48, total: 1 });
      if (path === `/games/${gameId}`) return Promise.resolve(game);
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([]);
      if (path === "/platforms" || path.startsWith("/releases") || path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data") || path.includes("/artwork-candidates")) return Promise.resolve([]);
      if (path.includes("/artwork-info")) return Promise.resolve({ source: "Placeholder" });
      if (path.endsWith("/state")) return Promise.resolve({ gameId, favorite: false, status: "None", rating: null, difficulty: null, completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null, updatedAt: "2026-01-01", version: 1 });
      if (path.endsWith("/achievements")) return Promise.resolve(undefined);
      if (path.endsWith("/play-capability")) return Promise.resolve({ gameId, available: false, state: "MissingRom", message: "No qualified copy.", platform: null, emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      if (path === "/system/playability") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    const view = render(<LibraryWorkspace route={route(undefined, gameId)} />);
    const dialog = await screen.findByRole("dialog", { name: "Focus Fixture" });
    await screen.findByRole("button", { name: "View details for Focus Fixture", hidden: true });
    fireEvent.click(within(dialog).getByRole("button", { name: "Close" }));
    view.rerender(<LibraryWorkspace route={route()} />);

    await waitFor(() => expect(screen.getByRole("button", { name: "View details for Focus Fixture" })).toHaveFocus());
  });

  it("closes the phone filter panel on Escape and returns focus to its trigger", async () => {
    render(<LibraryWorkspace route={route()} />);
    const trigger = await screen.findByRole("button", { name: "Filters & view" });
    fireEvent.click(trigger);
    expect(trigger).toHaveAttribute("aria-expanded", "true");
    fireEvent.keyDown(window, { key: "Escape" });
    await waitFor(() => expect(screen.getByRole("button", { name: "Filters & view" })).toHaveAttribute("aria-expanded", "false"));
    expect(screen.getByRole("button", { name: "Filters & view" })).toHaveFocus();
  });

  it("keeps a file search and shows the recorded identity, related paths and missing members", async () => {
    const artifact = { id: "archive", relativePath: "disc/game.zip", libraryId: "main", mediaType: "Archive",
      platform: "n64", size: 44, state: "Present", sha256: "abc123", lastSeenAt: "2026-11-28T10:00:00Z" };
    apiMock.mockImplementation((path: string) => {
      if (path.startsWith("/artifacts?")) return Promise.resolve({ items: [artifact], pageNumber: 1, total: 1, pageSize: 50 });
      if (path === "/libraries") return Promise.resolve([{ id: "secondary", name: "Backups" }]);
      if (path === "/artifacts/archive") return Promise.resolve({
        artifact, library: { id: "main", name: "Handhelds" }, evidence: [], findings: [],
        contentBlob: { sha256: "abc123", crc32: "f0e1", verifiedAt: "2026-11-24T11:00:00Z" },
        archiveMembers: [{ id: "entry", path: "../unsafe.bin", unsafePath: true, isDirectory: false, uncompressedSize: 12 }],
        bundles: [{ id: "bundle", kind: "Disc", name: "Example disc", state: "Incomplete",
          members: [{ artifactId: "companion", sequence: 1, role: "track", required: true, evidence: "track-one.bin" }],
          findings: ["Referenced file was not found: track-two.bin"] }],
        duplicates: [{ ...artifact, id: "copy", libraryId: "secondary", relativePath: "duplicate/game.zip" }],
      });
      throw new Error(`Unexpected request: ${path}`);
    });
    const files: Route = { page: "Library", section: "files" };
    const view = render(<LibraryWorkspace route={files} />);
    const search = screen.getByLabelText("Find files or paths");
    fireEvent.change(search, { target: { value: "game.zip" } });
    fireEvent.click(await screen.findByRole("button", { name: /game.zip/ }));
    expect(location.hash).toBe("#Library?view=files&id=archive");
    view.rerender(<LibraryWorkspace route={{ ...files, id: "archive" }} />);
    const drawer = await screen.findByRole("dialog");
    expect(within(drawer).getByText("Referenced file was not found: track-two.bin")).toBeInTheDocument();
    expect(within(drawer).getByText("../unsafe.bin")).toBeInTheDocument();
    expect(within(drawer).getByText("Unsafe archive path")).toBeInTheDocument();
    expect(within(drawer).getByRole("link", { name: "track-one.bin" })).toHaveAttribute("href", "#Library?view=files&id=companion");
    expect(within(drawer).getByRole("link", { name: "duplicate/game.zip" })).toHaveAttribute("href", "#Library?view=files&id=copy");
    expect(await within(drawer).findByText("Backups")).toBeInTheDocument();
    expect(within(drawer).getByText("abc123")).toBeInTheDocument();
    expect(within(drawer).getByText("f0e1")).toBeInTheDocument();
    expect(drawer.querySelector("time[datetime='2026-11-24T11:00:00Z']")).toBeInTheDocument();
    expect(drawer.querySelector("time[datetime='2026-11-28T10:00:00Z']")).toBeInTheDocument();
    view.rerender(<LibraryWorkspace route={files} />);
    expect(screen.getByLabelText("Find files or paths")).toHaveValue("game.zip");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("shows a recoverable status for an invalid game deep link", async () => {
    const gameId = "88888888-8888-8888-8888-888888888888";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 539 });
      if (path === `/games/${gameId}`) return Promise.reject(new Error("Not Found"));
      if (path === "/platforms" || path.startsWith("/releases")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route(undefined, gameId)} />);

    expect(await screen.findByRole("alert")).toHaveTextContent("Game details could not be opened");
    expect(screen.getByRole("link", { name: "Return to Library" })).toHaveAttribute("href", "#Library?view=games");
  });

  it("puts a direct play action on every game whose capability is available", async () => {
    const gameId = "11111111-1111-1111-1111-111111111111";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Playable Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "release-1", gameId, title: "Playable Fixture", platform: "n64" }]);
      if (path === "/platforms") return Promise.resolve([{ platform: "n64", games: 1, artifacts: 1, bytes: 1 }]);
      if (path === "/system/remote-players") return Promise.resolve({ switch: { configured: false, url: null, emulator: "Eden", prodKeysConfigured: false, titleKeysConfigured: false, sourceLibraryReadOnly: true, exactGameLaunch: false, message: "Not configured" } });
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([{ gameId, available: true, state: "Available", message: "Ready", platform: "n64", emulator: "N64Wasm", core: "n64wasm", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false }]);
      if (path.startsWith("/games/switch-play-capabilities?")) return Promise.resolve([{ gameId, available: false, state: "UnsupportedPlatform", message: "Only Switch games use Eden.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false, platform: "switch", player: "switch", supportsSavestates: false }]);
      if (path === `/games/${gameId}/play-sessions`) return new Promise(() => undefined);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route()} />);

    const play = await screen.findByRole("button", { name: "Play Playable Fixture in browser" });
    expect(screen.getByText("Browser ready")).toBeInTheDocument();
    fireEvent.click(play);
    expect(apiMock).toHaveBeenCalledWith(`/games/${gameId}/play-sessions`, { method: "POST" });
    expect(play).toHaveTextContent("Starting…");
  });

  it("opens a configured Switch player inside Ludarium", async () => {
    const gameId = "22222222-2222-2222-2222-222222222222";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Switch Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "release-2", gameId, title: "Switch Fixture", platform: "switch" }]);
      if (path === "/platforms") return Promise.resolve([{ platform: "switch", games: 1, artifacts: 1, bytes: 1 }]);
      if (path === "/system/remote-players") return Promise.resolve({ switch: { key: "switch", configured: true, reachable: true, running: false, embeddedAvailable: true, url: "https://host:1262/switch-player/", emulator: "Eden", platforms: ["switch"], prodKeysConfigured: true, titleKeysConfigured: true, sourceLibraryReadOnly: true, exactGameLaunch: false, supportsSavestates: false, automaticRestore: false, saveMode: "native-persistent", message: "Ready" } });
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([{ gameId, available: false, state: "UnsupportedPlatform", message: "Use Eden", platform: "switch", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false }]);
      if (path.startsWith("/games/switch-play-capabilities?")) return Promise.resolve([{ gameId, available: true, state: "Available", message: "Exact base game ready.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false, platform: "switch", player: "switch", supportsSavestates: false }]);
      if (path === `/games/${gameId}/switch-player-sessions`) return Promise.resolve({ id: "session-1", gameId, player: "switch", emulator: "Eden", platform: "switch", launchUrl: "about:blank", externalUrl: "https://host:1262/switch-player/", createdAt: "2026-01-01", expiresAt: "2026-01-01T22:00:00Z", exactGameLaunch: true, saveMode: "native-persistent" });
      if (path === "/switch-player-sessions/session-1") return Promise.resolve(undefined);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route("switch")} />);

    const play = await screen.findByRole("button", { name: "Play Switch Fixture in Ludarium's Eden player" });
    expect(screen.getByText("Eden ready")).toBeInTheDocument();
    fireEvent.click(play);
    expect(await screen.findByRole("dialog", { name: "Switch Fixture Eden player" }, { timeout: 5_000 })).toBeInTheDocument();
    expect(screen.getByTitle("Switch Fixture — embedded Eden player")).toHaveAttribute("src", "about:blank");
    expect(screen.getByText(/Source library protected/)).toBeInTheDocument();
  });

  it("starts Eden from the details of a Switch game that is not on the loaded page", async () => {
    // Opened by link or from Home: the shelf behind the drawer holds other games, so the shelf's
    // releases and capabilities know nothing about this one. The drawer's own must be used.
    const gameId = "26262626-2626-2626-2626-262626262626";
    const game = { id: gameId, title: "Linked Switch Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" };
    const capability = { gameId, available: true, state: "Available", message: "Exact base game ready.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false, platform: "switch", player: "switch", supportsSavestates: false };
    apiMock.mockImplementation((path: string) => {
      if (path === `/games/${gameId}`) return Promise.resolve(game);
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/platforms") return Promise.resolve([{ platform: "switch", games: 1, artifacts: 1, bytes: 1 }]);
      if (path === `/releases?gameId=${gameId}`) return Promise.resolve([{ id: "release-26", gameId, title: "Linked Switch Fixture", platform: "switch" }]);
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/artwork-candidates`)) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/artwork-info`)) return Promise.resolve({ source: "Placeholder" });
      if (path === `/games/${gameId}/state`) return Promise.resolve({ status: "Backlog", favorite: false, rating: null, playTimeMinutes: 0, version: 1 });
      if (path === `/games/${gameId}/achievements`) return Promise.resolve(undefined);
      if (path === `/games/${gameId}/play-capability`) return Promise.resolve({ gameId, available: false, state: "UnsupportedPlatform", message: "Use Eden", platform: "switch", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === `/games/${gameId}/switch-play-capability`) return Promise.resolve(capability);
      if (path === "/system/remote-players") return Promise.resolve({ switch: { key: "switch", configured: true, reachable: true, running: false, embeddedAvailable: true, url: "https://host:1262/switch-player/", emulator: "Eden", platforms: ["switch"], prodKeysConfigured: true, titleKeysConfigured: true, sourceLibraryReadOnly: true, exactGameLaunch: true, supportsSavestates: false, automaticRestore: false, saveMode: "native-persistent", message: "Ready" } });
      if (path === "/switch-player-sessions/session-26") return Promise.resolve(undefined);
      if (path === `/games/${gameId}/switch-player-sessions`) return Promise.resolve({ id: "session-26", gameId, player: "switch", emulator: "Eden", platform: "switch", launchUrl: "about:blank", externalUrl: "https://host:1262/switch-player/", createdAt: "2026-01-01", expiresAt: "2026-01-01T22:00:00Z", exactGameLaunch: true, saveMode: "native-persistent" });
      if (path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route(undefined, gameId)} />);

    fireEvent.click(await screen.findByRole("button", { name: "Play in Eden" }, { timeout: 5_000 }));
    expect(await screen.findByRole("dialog", { name: "Linked Switch Fixture Eden player" }, { timeout: 5_000 })).toBeInTheDocument();
    expect(apiMock).toHaveBeenCalledWith(`/games/${gameId}/switch-player-sessions`, { method: "POST" });
  }, 15_000);

  it("shows in the open details why Eden refused to start", async () => {
    const gameId = "27272727-2727-2727-2727-272727272727";
    apiMock.mockImplementation((path: string) => {
      if (path === `/games/${gameId}`) return Promise.resolve({ id: gameId, title: "Refused Switch Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" });
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path === "/platforms") return Promise.resolve([]);
      if (path === `/releases?gameId=${gameId}`) return Promise.resolve([{ id: "release-27", gameId, title: "Refused Switch Fixture", platform: "switch" }]);
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/artwork-candidates`)) return Promise.resolve([]);
      if (path.startsWith(`/games/${gameId}/artwork-info`)) return Promise.resolve({ source: "Placeholder" });
      if (path === `/games/${gameId}/state`) return Promise.resolve({ status: "Backlog", favorite: false, rating: null, playTimeMinutes: 0, version: 1 });
      if (path === `/games/${gameId}/achievements`) return Promise.resolve(undefined);
      if (path === `/games/${gameId}/play-capability`) return Promise.resolve({ gameId, available: false, state: "UnsupportedPlatform", message: "Use Eden", platform: "switch", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === `/games/${gameId}/switch-play-capability`) return Promise.resolve({ gameId, available: true, state: "Available", message: "Exact base game ready.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false, platform: "switch", player: "switch", supportsSavestates: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      if (path === `/games/${gameId}/switch-player-sessions`) return Promise.reject(new Error("The Eden player is not reachable."));
      if (path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route(undefined, gameId)} />);

    fireEvent.click(await screen.findByRole("button", { name: "Play in Eden" }, { timeout: 5_000 }));
    expect(await screen.findByText("The Eden player is not reachable.")).toBeInTheDocument();
  }, 15_000);

  it("heads a platform's shelf with its hardware and size", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [], page: 1, pageSize: 48, total: 0 });
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path === "/platforms") return Promise.resolve([{ platform: "switch", games: 41, artifacts: 60, bytes: 1 }]);
      if (path === "/system/remote-players") return Promise.resolve({});
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route("switch")} />);

    const hero = await screen.findByRole("region", { name: "switch in your library" });
    expect(within(hero).getByRole("heading", { level: 2, name: "switch" })).toBeInTheDocument();
    expect(hero.querySelector("img")).toHaveAttribute("src", "/platforms/switch-cutout.png");
    expect(hero).toHaveTextContent("41 games");
  });

  it("does not advertise Switch play when the base game is missing", async () => {
    const gameId = "33333333-3333-3333-3333-333333333333";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Ambiguous Switch Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "release-3", gameId, title: "Ambiguous Switch Fixture", platform: "switch" }]);
      if (path === "/platforms") return Promise.resolve([{ platform: "switch", games: 1, artifacts: 2, bytes: 1 }]);
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([{ gameId, available: false, state: "UnsupportedPlatform", message: "Use Eden", platform: "switch", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false }]);
      if (path.startsWith("/games/switch-play-capabilities?")) return Promise.resolve([{ gameId, available: false, state: "MissingBaseGame", message: "Updates and DLC cannot start alone.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false, platform: "switch", player: "switch", supportsSavestates: false }]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route("switch")} />);

    expect(await screen.findByText("The base game is missing")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Play Ambiguous Switch Fixture/ })).not.toBeInTheDocument();
    expect(screen.getAllByText("0 ready to play on this page").length).toBeGreaterThan(0);
  });

  it("keeps games usable when an optional capability service is unavailable", async () => {
    const gameId = "44444444-4444-4444-4444-444444444444";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Resilient Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "release-4", gameId, title: "Resilient Fixture", platform: "n64" }]);
      if (path === "/platforms") return Promise.resolve([{ platform: "n64", games: 1, artifacts: 1, bytes: 1 }]);
      if (path.startsWith("/games/play-capabilities?")) return Promise.reject(new Error("Player capability service unavailable"));
      if (path.startsWith("/games/switch-play-capabilities?")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route()} />);

    expect(await screen.findByText("Resilient Fixture")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Play Resilient Fixture/ })).not.toBeInTheDocument();
    expect(screen.queryByText("The library is temporarily unavailable")).not.toBeInTheDocument();
    expect(screen.getByText("Play status is temporarily incomplete.")).toBeInTheDocument();
    expect(screen.getByText("Play readiness is incomplete")).toBeInTheDocument();
    expect(screen.queryByText("0 ready to play on this page")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Check again" })).toBeInTheDocument();
  });

  it("asks for each game detail once and shares the session-wide lists between games", async () => {
    const games = ["66666666-6666-6666-6666-666666666661", "66666666-6666-6666-6666-666666666662"].map((id, index) => ({ id, title: `Counted Fixture ${index + 1}`, createdAt: "2026-01-01", version: 1, origin: "Scan" }));
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: games, page: 1, pageSize: 48, total: 2 });
      if (path === "/platforms") return Promise.resolve([{ platform: "psvita", games: 2, artifacts: 2, bytes: 1 }]);
      if (path.startsWith("/releases?gameId=")) {
        const gameId = path.split("=")[1];
        return Promise.resolve([{ id: `release-${gameId}`, gameId, title: "Counted", platform: "psvita", version: 1, origin: "Scan" }]);
      }
      if (path.startsWith("/releases")) return Promise.resolve([]);
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([]);
      if (path.includes("/artwork-info")) return Promise.resolve({ source: "Placeholder" });
      if (path.endsWith("/state")) return Promise.resolve({ status: "Backlog", favorite: false, rating: null, version: 1 });
      if (path.endsWith("/achievements")) return Promise.resolve(undefined);
      if (path.endsWith("/play-capability")) return Promise.resolve({ available: false, state: "MissingRom", message: "No qualified copy.", platform: "psvita", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === "/system/remote-players") return Promise.resolve({});
      if (path.includes("/artwork-candidates") || path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });
    const calls = (predicate: (path: string) => boolean) => apiMock.mock.calls.filter(([path]) => predicate(path)).length;

    render(<LibraryWorkspace route={route()} />);
    fireEvent.click(await screen.findByRole("button", { name: "View details for Counted Fixture 1" }));
    await screen.findByText(/1 stored version across/);
    await waitFor(() => expect(calls((path) => path.startsWith(`/games/${games[0].id}/artwork-info`))).toBe(1));

    // Every detail source is asked once; the artwork waits for the platform instead of being
    // fetched without it first.
    for (const resource of ["claims", "tags", "state", "relations", "media", "achievements", "data", "play-capability"])
      expect(calls((path) => path === `/games/${games[0].id}/${resource}`), resource).toBe(1);
    expect(calls((path) => path === `/releases?gameId=${games[0].id}`)).toBe(1);
    expect(apiMock).toHaveBeenCalledWith(`/games/${games[0].id}/artwork-info?platform=psvita`, expect.anything());
    expect(calls((path) => path === `/games/${games[0].id}/artwork-info`)).toBe(0);
    expect(calls((path) => path.startsWith(`/games/${games[0].id}/artwork-candidates`))).toBe(1);

    // A second game reuses the collection list and the player configuration.
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    fireEvent.click(await screen.findByRole("button", { name: "View details for Counted Fixture 2" }));
    await waitFor(() => expect(calls((path) => path.startsWith(`/games/${games[1].id}/artwork-info`))).toBe(1));
    expect(calls((path) => path === "/collections")).toBe(1);
    expect(calls((path) => path === "/system/remote-players")).toBe(1);
  });

  it("shows partial game details with a focused retry when one detail source fails", async () => {
    const gameId = "55555555-5555-5555-5555-555555555555";
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections" || path === "/tags") return Promise.resolve([]);
      if (path.startsWith("/games?")) return Promise.resolve({ items: [{ id: gameId, title: "Partial Detail Fixture", createdAt: "2026-01-01", version: 1, origin: "Scan" }], page: 1, pageSize: 48, total: 1 });
      if (path.startsWith("/releases")) return Promise.resolve([{ id: "release-5", gameId, title: "Partial Detail Fixture", platform: "n64" }]);
      if (path === "/platforms") return Promise.resolve([{ platform: "n64", games: 1, artifacts: 1, bytes: 1 }]);
      if (path.startsWith("/games/play-capabilities?")) return Promise.resolve([]);
      if (path.startsWith("/games/switch-play-capabilities?")) return Promise.resolve([]);
      if (path === `/releases?gameId=${gameId}`) return Promise.resolve([{ id: "release-5", gameId, title: "Partial Detail Fixture", platform: "n64" }]);
      if (path.startsWith(`/games/${gameId}/artwork-candidates`)) return Promise.reject(new Error("Artwork unavailable"));
      if (path.startsWith(`/games/${gameId}/artwork-info`)) return Promise.resolve({ source: "Placeholder" });
      if (path === `/games/${gameId}/state`) return Promise.resolve({ status: "Backlog", favorite: false, rating: null, playTimeMinutes: 0, version: 1 });
      if (path === `/games/${gameId}/achievements`) return Promise.resolve(undefined);
      if (path === `/games/${gameId}/play-capability`) return Promise.resolve({ gameId, available: false, state: "MissingGame", message: "No qualified copy.", platform: "n64", emulator: null, core: null, desktopRecommended: true, checkedAt: "2026-01-01", automaticRestore: false });
      if (path === `/games/${gameId}/switch-play-capability`) return Promise.resolve({ gameId, available: false, state: "UnsupportedPlatform", message: "Not a Switch game.", emulator: "Eden", desktopRecommended: true, checkedAt: "2026-01-01" });
      if (path === "/system/remote-players") return Promise.resolve({ switch: { configured: false, url: null, emulator: "Eden", prodKeysConfigured: false, titleKeysConfigured: false, sourceLibraryReadOnly: true, exactGameLaunch: false, message: "Not configured" } });
      if (path === "/collections" || path.endsWith("/claims") || path.endsWith("/tags") || path.endsWith("/relations") || path.endsWith("/media") || path.endsWith("/data")) return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<LibraryWorkspace route={route()} />);
    fireEvent.click(await screen.findByRole("button", { name: "View details for Partial Detail Fixture" }));

    expect(location.hash).toContain(`id=${gameId}`);

    expect(await screen.findByText("Some details couldn’t be loaded.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Retry details" })).toBeInTheDocument();
    expect(screen.getByRole("tab", { name: "Saves & states" })).toBeInTheDocument();
    expect(screen.getByText("More details")).toBeInTheDocument();
  });

  it("renders a smart collection and its live rule", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/collections") return Promise.resolve([{ id: "set-1", name: "Playing now", description: "Current rotation", kind: "Smart", rule: { status: "Playing", tags: ["co-op"] }, pinned: true, version: 1, gameCount: 1, createdAt: "2026-01-01", updatedAt: "2026-01-01" }]);
      if (path.startsWith("/collections/set-1/games")) return Promise.resolve({ items: [{ id: "game-1", title: "Synthetic Game", createdAt: "2026-01-01", version: 1, origin: "Manual" }], pageNumber: 1, pageSize: 100, total: 1 });
      if (path === "/releases?ids=game-1") return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });
    render(<LibraryWorkspace route={{ page: "Library", section: "collections", id: "set-1" }} />);
    expect(await screen.findByRole("heading", { name: "Playing now" })).toBeInTheDocument();
    expect(screen.getByText(/status Playing/)).toBeInTheDocument();
    expect(screen.getByText("Synthetic Game")).toBeInTheDocument();
  });
});
