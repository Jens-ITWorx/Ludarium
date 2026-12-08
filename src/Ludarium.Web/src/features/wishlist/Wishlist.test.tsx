// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Wishlist } from "./Wishlist";

const { apiMock, apiBlobMock } = vi.hoisted(() => ({ apiMock: vi.fn(), apiBlobMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, init?: RequestInit) => apiMock(path, init),
  apiBlob: (path: string, signal?: AbortSignal) => apiBlobMock(path, signal),
  apiDownload: vi.fn().mockResolvedValue(undefined),
  apiUpload: vi.fn().mockResolvedValue({}),
  platformName: (platform: string | null) => platform === "nes" ? "Nintendo Entertainment System" : platform || "Unknown",
}));

describe("Wishlist", () => {
  beforeEach(() => {
    apiBlobMock.mockReset().mockResolvedValue(null);
    apiMock.mockReset().mockImplementation((path: string) => {
      if (path === "/platforms") return Promise.resolve([{ platform: "nes", games: 4, artifacts: 4, bytes: 4 }]);
      if (path === "/wishlist/summary") return Promise.resolve({ total: 1, highPriority: 1, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [{ id: "wish-1", gameId: "game-1", title: "Metroid", platform: "nes", priority: "High", notes: "Find a copy", status: "Interested", desiredPrice: null, currentPrice: null, currency: "EUR", storeName: null, storeUrl: null, edition: null, region: null, releaseDate: null, externalProvider: null, externalId: null, artworkUrl: null, createdAt: "2026-01-01", updatedAt: "2026-01-01", version: 1 }], total: 1, pageNumber: 1, pageSize: 24 });
      throw new Error(`Unexpected API request: ${path}`);
    });
  });
  afterEach(() => cleanup());

  it("shows saved wishes and sends text filters to the API", async () => {
    render(<Wishlist />);
    expect(await screen.findByText("Metroid")).toBeInTheDocument();
    expect(screen.getByText("Metroid").closest("button")?.querySelector(".wishlist-cover")).toHaveAttribute("data-platform", "nes");
    await waitFor(() => expect(apiBlobMock).toHaveBeenCalledWith("/games/game-1/artwork?platform=nes", expect.anything()));
    fireEvent.change(screen.getByLabelText("Search wishlist"), { target: { value: "metro" } });
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith(expect.stringContaining("q=metro"), expect.objectContaining({ signal: expect.any(AbortSignal) })));
    expect(screen.getByText("Find a copy")).toBeInTheDocument();
  });

  it("keeps an empty wishlist focused while leaving import reachable", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/platforms") return Promise.resolve([]);
      if (path === "/wishlist/summary") return Promise.resolve({ total: 0, highPriority: 0, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [], total: 0, pageNumber: 1, pageSize: 24 });
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<Wishlist />);
    expect(await screen.findByRole("heading", { name: "Your wishlist is ready" })).toBeInTheDocument();
    expect(screen.queryByLabelText("Search wishlist")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Import wishlist" })).toBeInTheDocument();
  });

  it("replaces a failed remote cover with the deterministic heart fallback", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === "/platforms") return Promise.resolve([]);
      if (path === "/wishlist/summary") return Promise.resolve({ total: 1, highPriority: 0, upcoming: 0, priceDrops: 0, acquired: 0 });
      if (path.startsWith("/wishlist?")) return Promise.resolve({ items: [{ id: "wish-remote", gameId: null, title: "Remote", platform: "nes", priority: "Normal", notes: null, status: "Interested", desiredPrice: null, currentPrice: null, currency: "EUR", storeName: null, storeUrl: null, edition: null, region: null, releaseDate: null, externalProvider: "fixture", externalId: "1", artworkUrl: "https://invalid.example/cover.webp", createdAt: "2026-01-01", updatedAt: "2026-01-01", version: 1 }], total: 1, pageNumber: 1, pageSize: 24 });
      throw new Error(`Unexpected API request: ${path}`);
    });

    render(<Wishlist />);
    const image = await screen.findByRole("presentation", { hidden: true }).catch(() => document.querySelector(".wishlist-cover img"));
    expect(image).not.toBeNull();
    fireEvent.error(image as Element);
    await waitFor(() => expect(document.querySelector(".wishlist-cover img")).toBeNull());
    expect(document.querySelector(".wishlist-cover")?.textContent).toContain("♥");
  });
});
