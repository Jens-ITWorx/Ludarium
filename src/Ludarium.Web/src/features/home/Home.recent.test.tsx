// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { apiBlob } from "../../api/client";
import { Home } from "./Home";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => options === undefined ? apiMock(path) : apiMock(path, options),
  apiBlob: vi.fn().mockResolvedValue(null),
  bytes: () => "1 GB",
  platformName: (value: string | null) => value ?? "Unknown",
}));

describe("Home recently played", () => {
  beforeEach(() => {
    apiMock.mockReset().mockImplementation((path: string) => {
      if (path === "/scans" || path === "/platforms" || path === "/libraries") return Promise.resolve([]);
      if (path === "/system/storage") return Promise.resolve({ libraries: [] });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [] });
      if (path === "/wishlist/summary") return Promise.resolve({ total: 0, highPriority: 0, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path === "/games/recently-played?limit=6") return Promise.resolve([{
        game: { id: "game-1", title: "Banjo-Kazooie", createdAt: "2026-01-01", version: 1, origin: "Scan" },
        state: { gameId: "game-1", favorite: true, status: "Playing", rating: null, difficulty: null, completionPercent: 35, notes: null, playCount: 4, lastPlayedAt: new Date().toISOString(), updatedAt: new Date().toISOString(), version: 4 },
      }]);
      if (path.startsWith("/games/play-capabilities?ids=")) return Promise.resolve([{
        gameId: "game-1", available: true, state: "Available", message: "Ready", platform: "n64", emulator: "N64Wasm", core: "n64wasm", desktopRecommended: true, checkedAt: new Date().toISOString(), automaticRestore: true,
      }]);
      // Every native player is asked, so Recently Played can resume a Dolphin title too.
      if (/^\/games\/[a-z0-9]+-play-capabilities\?ids=/.test(path)) return Promise.resolve([]);
      if (path === "/games/game-1/play-sessions") return Promise.resolve({
        id: "session-1", gameId: "game-1", state: "Ready", platform: "n64", emulator: "N64Wasm", core: "n64wasm", launchUrl: "about:blank", createdAt: new Date().toISOString(), expiresAt: new Date(Date.now() + 60_000).toISOString(), endedAt: null, errorCode: null, errorMessage: null,
      });
      if (path === "/play-sessions/session-1") return Promise.resolve(undefined);
      throw new Error(`Unexpected API request: ${path}`);
    });
  });
  afterEach(() => {
    cleanup();
    vi.mocked(apiBlob).mockReset().mockResolvedValue(null);
  });

  it("offers a qualified one-click resume and a reliable details fallback", async () => {
    render(<Home status={null} refresh={vi.fn()} />);

    expect(await screen.findByRole("heading", { level: 1, name: "Jump back in" })).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Resume" })).toBeInTheDocument();
    await waitFor(() => expect(document.querySelector(".home-recent-cover")).toHaveAttribute("data-platform", "n64"));
    // The title carries the way to the details; a second control pointing at the same place only
    // took room away from the name.
    const details = screen.getByRole("link", { name: "Open details for Banjo-Kazooie" });
    expect(details).toHaveAttribute("href", "#Library?view=games&id=game-1");
    expect(details).toHaveTextContent("Banjo-Kazooie");
    expect(screen.getByRole("progressbar", { name: "Game completion" })).toHaveAttribute("value", "35");
    expect(screen.getByText("35%")).toBeInTheDocument();
    expect(screen.getAllByRole("link", { name: /Open details for/ })).toHaveLength(1);
    // The moment and the count are separate pieces of text, so each is translated as a whole.
    expect(screen.getByText("4 sessions").parentElement).toHaveTextContent("Just played · 4 sessions");
    fireEvent.click(screen.getByRole("button", { name: "Resume" }));
    // The player is a lazily loaded chunk, so its first render can take longer than one tick on a busy runner.
    expect(await screen.findByLabelText("Browser player for Banjo-Kazooie", {}, { timeout: 5_000 })).toBeInTheDocument();
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/games/game-1/play-sessions", { method: "POST" }));
  });
  it("puts play first and keeps the archive status as a compact second row", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/scans" || path === "/platforms" || path === "/libraries") return Promise.resolve([]);
      if (path === "/system/storage") return Promise.resolve({ libraries: [] });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [] });
      if (path === "/wishlist/summary") return Promise.resolve({ total: 0, highPriority: 0, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path === "/system/playability") return Promise.resolve({ ready: 19, supported: 25 });
      if (path === "/games/recently-played?limit=6") return Promise.resolve(["game-1", "game-2", "game-3"].map((id, index) => ({
        game: { id, title: ["Banjo-Kazooie", "Crash Bandicoot", "Animal Crossing"][index], createdAt: "2026-01-01", version: 1, origin: "Scan" },
        state: { gameId: id, favorite: false, status: "Playing", rating: null, difficulty: null, completionPercent: null, notes: null, playCount: 2, lastPlayedAt: new Date().toISOString(), updatedAt: new Date().toISOString(), version: 1 },
      })));
      if (path.startsWith("/games/play-capabilities?ids=")) return Promise.resolve([]);
      if (/^\/games\/[a-z0-9]+-play-capabilities\?ids=/.test(path)) return Promise.resolve([]);
      return Promise.resolve([]);
    });
    const status = { libraries: 3, games: 385, releases: 394, artifacts: 15000, totalBytes: 3_000_000_000_000, openReviews: 18, criticalFindings: 0, missingArtifacts: 361, duplicateBytes: 0, unknownArtifacts: 6, activeScans: 0, rootsRequiringAttention: 0 };
    const { container } = render(<Home status={status as never} refresh={vi.fn()} />);

    const play = await screen.findByRole("region", { name: "Jump back in" });
    // The most recent game leads; the others follow; nothing about archive upkeep comes first.
    expect(container.querySelector("section")).toBe(play);
    expect(play.querySelector(".home-play-lead")).toHaveTextContent("Banjo-Kazooie");
    expect(play.querySelectorAll(".home-recent-list > article")).toHaveLength(2);
    expect(await screen.findByRole("link", { name: "19 games ready to play" })).toHaveAttribute("href", "#Library?view=games&playable=true");

    // The archive status is still there, as a heading below play, without the film or the scene.
    const archive = container.querySelector(".home-status")!;
    expect(archive).toHaveClass("is-compact");
    expect(screen.queryByRole("heading", { level: 1, name: /archive/i })).not.toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 2, name: "Review your archive at your pace" })).toBeInTheDocument();
    expect(archive.querySelector("video, .archive-scene")).toBeNull();
    expect(play.compareDocumentPosition(archive) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    // One list of recent games, not the old shelf below the status as well.
    expect(screen.queryByRole("heading", { name: "Recently played" })).not.toBeInTheDocument();
  });

  it("keeps the place for play while the slower Home sections still load", async () => {
    // The storage overview never answers here: before, Home showed the full archive hero until every
    // section had arrived, then jumped to play once the recent games came in with the rest.
    const recentAware = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) =>
      path === "/system/storage" ? new Promise(() => undefined) : recentAware(path, options));
    const status = { libraries: 3, games: 385, releases: 394, artifacts: 15000, totalBytes: 1, openReviews: 0, criticalFindings: 0, missingArtifacts: 0, duplicateBytes: 0, unknownArtifacts: 0, activeScans: 0, rootsRequiringAttention: 0 };
    const { container } = render(<Home status={status as never} refresh={vi.fn()} />);

    // Before anything has arrived: a placeholder in the shape of play, and the compact status row.
    expect(container.querySelector(".home-play")).toHaveAttribute("aria-busy", "true");
    expect(container.querySelector(".home-status")).toHaveClass("is-compact");
    expect(container.querySelector("video, .archive-scene")).toBeNull();

    // The recent games arrive on their own, without waiting for the storage overview.
    expect(await screen.findByRole("heading", { level: 1, name: "Jump back in" })).toBeInTheDocument();
    expect(container.querySelector(".home-play-lead")).toHaveTextContent("Banjo-Kazooie");
    expect(await screen.findByRole("button", { name: "Resume" })).toBeInTheDocument();
  });

  it("shows the full archive hero once it is known that nothing was played", async () => {
    const recentAware = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) =>
      path === "/games/recently-played?limit=6" ? Promise.resolve([]) : recentAware(path, options));
    const status = { libraries: 3, games: 385, releases: 394, artifacts: 15000, totalBytes: 1, openReviews: 0, criticalFindings: 0, missingArtifacts: 0, duplicateBytes: 0, unknownArtifacts: 0, activeScans: 0, rootsRequiringAttention: 0 };
    const { container } = render(<Home status={status as never} refresh={vi.fn()} />);
    await waitFor(() => expect(container.querySelector(".home-status")).not.toHaveClass("is-compact"));
    expect(container.querySelector(".home-play")).toBeNull();
    expect(screen.getByRole("heading", { level: 1 })).toBeInTheDocument();
  });

  it("names the one thing a fresh install has to do", async () => {
    apiMock.mockReset().mockImplementation((path: string) => {
      if (path === "/scans" || path === "/platforms" || path === "/libraries") return Promise.resolve([]);
      if (path === "/system/storage") return Promise.resolve({ libraries: [] });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [] });
      if (path === "/wishlist/summary") return Promise.resolve({ total: 0, highPriority: 0, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path === "/games/recently-played?limit=6") return Promise.resolve([]);
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<Home status={{ libraries: 0, games: 0, releases: 0, artifacts: 0, totalBytes: 0, openReviews: 0, criticalFindings: 0, missingArtifacts: 0, duplicateBytes: 0, unknownArtifacts: 0, activeScans: 0, rootsRequiringAttention: 0 } as never} refresh={vi.fn()} />);

    // "Your archive looks good" plus a scan that silently does nothing was the previous answer.
    expect(await screen.findByRole("heading", { name: "Add your first library" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Add a library" })).toHaveAttribute("href", "#Settings?view=libraries");
    expect(screen.getByRole("heading", { name: "Three steps to a working library" })).toBeInTheDocument();
  });

  it("shows recently added games as a shelf of covers that open their details", async () => {
    vi.mocked(apiBlob).mockResolvedValue(new Blob(["cover"], { type: "image/png" }));
    const base = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) => {
      if (path === "/games?sort=recent&page=1&pageSize=24") return Promise.resolve({ items: [
        { id: "new-1", title: "Star Runner", createdAt: "2026-11-18", version: 1, origin: "Scan" },
        { id: "new-2", title: "Moon Harbor", createdAt: "2026-11-17", version: 1, origin: "Scan" },
      ], page: 1, pageSize: 24, total: 2 });
      return base(path, options);
    });
    render(<Home status={null} refresh={vi.fn()} />);

    const shelf = await screen.findByRole("region", { name: "Recently added" });
    expect(shelf.querySelectorAll(".home-shelf-cover")).toHaveLength(2);
    expect(screen.getByRole("link", { name: "Star Runner" })).toHaveAttribute("href", "#Library?view=games&id=new-1");
  });

  it("leaves games without a cover out of the recently added shelf", async () => {
    vi.mocked(apiBlob).mockImplementation((path: string) =>
      Promise.resolve(path.startsWith("/games/new-1/") ? new Blob(["cover"], { type: "image/png" }) : null));
    const base = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) => {
      if (path === "/games?sort=recent&page=1&pageSize=24") return Promise.resolve({ items: [
        { id: "new-1", title: "Star Runner", createdAt: "2026-11-18", version: 1, origin: "Scan" },
        { id: "new-2", title: "cat-bkip", createdAt: "2026-11-17", version: 1, origin: "Scan" },
      ], page: 1, pageSize: 24, total: 2 });
      return base(path, options);
    });
    render(<Home status={null} refresh={vi.fn()} />);

    expect(await screen.findByRole("link", { name: "Star Runner" })).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole("link", { name: "cat-bkip" })).not.toBeInTheDocument());
  });

  it("shows the shelves with the recent games, without waiting for the slower sections", async () => {
    vi.mocked(apiBlob).mockResolvedValue(new Blob(["cover"], { type: "image/png" }));
    const base = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) => {
      if (path === "/games?sort=recent&page=1&pageSize=24") return Promise.resolve({ items: [
        { id: "new-1", title: "Star Runner", createdAt: "2026-11-18", version: 1, origin: "Scan" },
      ], page: 1, pageSize: 24, total: 1 });
      // The storage overview and the scans can take seconds on a large archive.
      if (path === "/system/storage" || path === "/scans") return new Promise(() => undefined);
      return base(path, options);
    });
    render(<Home status={null} refresh={vi.fn()} />);

    expect(await screen.findByRole("region", { name: "Recently added" })).toBeInTheDocument();
  });

  it("shows platforms as hardware cards that open the platform in the library", async () => {
    const base = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: unknown) => {
      if (path === "/platforms") return Promise.resolve([
        { platform: "switch", games: 41, artifacts: 60, bytes: 1 },
        { platform: "n64", games: 1, artifacts: 1, bytes: 1 },
      ]);
      return base(path, options);
    });
    render(<Home status={null} refresh={vi.fn()} />);

    const shelf = await screen.findByRole("region", { name: "Platforms" });
    const card = screen.getByRole("link", { name: /switch\s*41 games/i });
    expect(shelf).toContainElement(card);
    expect(card).toHaveAttribute("href", "#Library?view=games&platform=switch");
    expect(card.querySelector("img")).toHaveAttribute("src", "/platforms/switch-cutout.png");
    expect(screen.getByRole("link", { name: /n64\s*1 game$/i })).toBeInTheDocument();
  });

  describe("hero film", () => {
    // The archive hero was once a looping 2 MB film. It carried no information and kept a core busy,
    // so Home shows none on any screen (ADR 0096).
    beforeEach(() => {
      const recentAware = apiMock.getMockImplementation()!;
      apiMock.mockImplementation((path: string, options?: unknown) =>
        path === "/games/recently-played?limit=6" ? Promise.resolve([]) : recentAware(path, options));
    });

    it("never plays a film, even on a desktop that allows motion", async () => {
      const original = window.matchMedia;
      window.matchMedia = vi.fn((query: string) => ({
        matches: true, media: query, onchange: null, addEventListener: vi.fn(), removeEventListener: vi.fn(),
        addListener: vi.fn(), removeListener: vi.fn(), dispatchEvent: vi.fn(),
      })) as unknown as typeof window.matchMedia;
      try {
        const { container } = render(<Home status={null} refresh={vi.fn()} />);
        await screen.findByRole("heading", { level: 1, name: "Checking your archive…" });
        expect(container.querySelector("video")).toBeNull();
      } finally {
        window.matchMedia = original;
      }
    });
  });
});
