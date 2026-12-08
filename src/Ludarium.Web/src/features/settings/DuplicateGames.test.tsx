// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { DuplicateGames } from "./DuplicateGames";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  platformName: (value: string) => value.toUpperCase(),
}));

const group = {
  titleKey: "twin quest", title: "Twin Quest", suggestedSurvivorId: "keep",
  games: [
    { id: "keep", title: "Twin Quest", origin: "Scan", version: 3, artifacts: 2, platforms: ["gb"], manualClaims: 0, onWishlist: false, hasUserState: true, operatorArtwork: 0 },
    { id: "drop", title: "Twin Quest", origin: "Scan", version: 1, artifacts: 1, platforms: ["gba"], manualClaims: 1, onWishlist: true, hasUserState: false, operatorArtwork: 0 },
  ],
};
const preview = (conflicts: string[] = []) => ({ survivorId: "keep", mergedIds: ["drop"], title: "Twin Quest", artifacts: 1, releases: 1, claims: 2, artwork: 0, saveData: 0, conflicts, notes: [] });

describe("duplicate games", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("previews, merges with the previewed versions and lists the merge for undo", async () => {
    let merged = false;
    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/games/duplicates") return Promise.resolve(merged ? [] : [group]);
      if (path === "/games/merges?limit=20") return Promise.resolve(merged
        ? [{ id: "m1", survivorId: "keep", mergedIds: ["drop"], title: "Twin Quest", actor: "local-admin", createdAt: "2026-10-22T20:00:00Z", undoneAt: null }] : []);
      if (path === "/games/merge-preview") return Promise.resolve(preview());
      if (path === "/games/merge") {
        expect(JSON.parse(options!.body!)).toEqual({ survivorId: "keep", mergedIds: ["drop"], expectedVersions: { keep: 3, drop: 1 } });
        merged = true;
        return Promise.resolve({});
      }
      if (path === "/games/merges/m1/undo") return Promise.resolve(undefined);
      return Promise.reject(new Error(`Unexpected request: ${path}`));
    });
    render(<DuplicateGames />);

    expect(await screen.findByText(/Keeps · 2 files · GB/)).toBeInTheDocument();
    expect(screen.getByText(/Merges · 1 file · GBA · your edits · wishlist/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Preview merge" }));
    expect(await screen.findByText(/1 file, 1 release, 0 covers and 0 saves move\./)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Merge" }));
    fireEvent.click(await screen.findByRole("button", { name: "Merge games" }));

    expect(await screen.findByText("No duplicate games")).toBeInTheDocument();
    fireEvent.click(await screen.findByRole("button", { name: "Undo" }));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/games/merges/m1/undo", { method: "POST" }));
  });

  it("blocks a merge whose preview reports a conflict", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/games/duplicates") return Promise.resolve([group]);
      if (path === "/games/merges?limit=20") return Promise.resolve([]);
      if (path === "/games/merge-preview") return Promise.resolve(preview(["More than one of the games is on the wishlist. Remove all but one wishlist entry first."]));
      return Promise.reject(new Error(`Unexpected request: ${path}`));
    });
    render(<DuplicateGames />);
    fireEvent.click(await screen.findByRole("button", { name: "Preview merge" }));

    expect(await screen.findByText(/More than one of the games is on the wishlist/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Merge" })).toBeDisabled();
  });
});
