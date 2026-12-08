// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Game, GameDataItem } from "../../api/types";
import { GameDataPanel } from "./LibraryWorkspace";

const { apiMock, apiDownloadMock, apiUploadMock } = vi.hoisted(() => ({
  apiMock: vi.fn(), apiDownloadMock: vi.fn(), apiUploadMock: vi.fn(),
}));

vi.mock("../../api/client", () => ({
  api: (path: string, init?: RequestInit) => apiMock(path, init),
  apiBlob: vi.fn(),
  apiDownload: (...args: unknown[]) => apiDownloadMock(...args),
  apiUpload: (...args: unknown[]) => apiUploadMock(...args),
  bytes: (value: number) => `${value} B`,
  platformName: (platform: string) => platform,
}));

const game: Game = { id: "game-1", title: "Synthetic Quest", createdAt: "2026-08-10T00:00:00Z", version: 1, origin: "Manual" };
const item: GameDataItem = {
  entry: {
    id: "entry-1", gameId: game.id, kind: "Save", name: "Main campaign", emulator: "mGBA",
    device: "Steam Deck", notes: "Before the final dungeon", currentRevisionId: "revision-2",
    revisionCount: 2, createdAt: "2026-08-10T00:00:00Z", updatedAt: "2026-08-10T01:00:00Z", version: 2,
  },
  currentRevision: {
    id: "revision-2", entryId: "entry-1", sequence: 2, fileName: "slot-1.sav",
    contentType: "application/octet-stream", length: 24, sha256: "b".repeat(64),
    location: "game/entry/revision.bin", sourceType: "ManualUpload", sourceId: "local-admin",
    createdAt: "2026-08-10T01:00:00Z",
  },
};

describe("GameDataPanel", () => {
  afterEach(cleanup);
  beforeEach(() => {
    apiMock.mockReset().mockResolvedValue({ items: [item.currentRevision], pageNumber: 1, pageSize: 100, total: 1 });
    apiDownloadMock.mockReset().mockResolvedValue(undefined);
    apiUploadMock.mockReset().mockResolvedValue(item);
  });

  it("presents current evidence and loads revision history on demand", async () => {
    render(<GameDataPanel game={game} items={[item]} setItems={vi.fn()} />);
    expect(screen.getByText("Main campaign")).toBeInTheDocument();
    expect(screen.getByText("bbbbbbbbbbbb…")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Download current" }));
    expect(apiDownloadMock).toHaveBeenCalledWith(expect.stringContaining("revision-2/content"), "slot-1.sav");
    fireEvent.click(screen.getByText("2 revisions · immutable history"));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith(expect.stringContaining("/entry-1/revisions"), undefined));
  });

  it("uploads a new app-owned save through the idempotent revision route", async () => {
    render(<GameDataPanel game={game} items={[]} setItems={vi.fn()} />);
    fireEvent.change(screen.getByLabelText("Name"), { target: { value: "Main campaign" } });
    const file = new File(["synthetic save"], "slot-1.sav", { type: "application/octet-stream" });
    fireEvent.change(screen.getByLabelText(/Save or state file/), { target: { files: [file] } });
    fireEvent.submit(screen.getByRole("button", { name: "Add to vault" }).closest("form")!);
    await waitFor(() => expect(apiUploadMock).toHaveBeenCalled());
    const [path, uploadedFile, headers] = apiUploadMock.mock.calls[0] as [string, File, Record<string, string>];
    expect(path).toMatch(/\/data\/.+\/revisions\/.+$/);
    expect(path).not.toContain("?");
    expect(uploadedFile).toBe(file);
    const metadata = JSON.parse(atob(headers["X-Ludarium-Game-Data"]));
    expect(metadata).toMatchObject({ kind: "Save", name: "Main campaign", fileName: "slot-1.sav", expectedVersion: 0 });
    expect(await screen.findByText(/stored as revision 1/i)).toBeInTheDocument();
  });
});
