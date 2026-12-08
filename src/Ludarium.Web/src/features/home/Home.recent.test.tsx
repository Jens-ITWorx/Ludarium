// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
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
      if (/^\/games\/[a-z]+-play-capabilities\?ids=/.test(path)) return Promise.resolve([]);
      if (path === "/games/game-1/play-sessions") return Promise.resolve({
        id: "session-1", gameId: "game-1", state: "Ready", platform: "n64", emulator: "N64Wasm", core: "n64wasm", launchUrl: "about:blank", createdAt: new Date().toISOString(), expiresAt: new Date(Date.now() + 60_000).toISOString(), endedAt: null, errorCode: null, errorMessage: null,
      });
      if (path === "/play-sessions/session-1") return Promise.resolve(undefined);
      throw new Error(`Unexpected API request: ${path}`);
    });
  });
  afterEach(() => cleanup());

  it("offers a qualified one-click resume and a reliable details fallback", async () => {
    render(<Home status={null} refresh={vi.fn()} />);

    expect(await screen.findByRole("heading", { name: "Recently played" })).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Resume" })).toBeInTheDocument();
    await waitFor(() => expect(document.querySelector(".home-recent-cover")).toHaveAttribute("data-platform", "n64"));
    // The title carries the way to the details; a second control pointing at the same place only
    // took room away from the name.
    const details = screen.getByRole("link", { name: "Open details for Banjo-Kazooie" });
    expect(details).toHaveAttribute("href", "#Library?view=games&id=game-1");
    expect(details).toHaveTextContent("Banjo-Kazooie");
    expect(screen.getAllByRole("link", { name: /Open details for/ })).toHaveLength(1);
    expect(screen.getByText("Just played · 4 sessions")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Resume" }));
    expect(await screen.findByLabelText("Browser player for Banjo-Kazooie")).toBeInTheDocument();
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/games/game-1/play-sessions", { method: "POST" }));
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

});
