// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { LibraryOrganisation } from "./LibraryOrganisation";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  platformName: (value: string) => value.toUpperCase(),
}));

const library = "11111111-1111-1111-1111-111111111111";
const plan = {
  digest: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  generatedAt: "2026-11-20T10:00:00Z",
  moves: [
    { artifactId: "a1", libraryId: library, from: "roms/PS1/tekken.chd", to: "roms/psx/Tekken 3/tekken.chd", platform: "psx", gameId: "g1", title: "Tekken 3", reason: "Moves from PS1 to psx; loose file gathered into its title folder." },
  ],
  review: [
    { libraryId: library, platform: "psx", folder: "roms/psx", gameId: null, title: null, reason: "No game is linked to these files yet.", fileCount: 1, files: [{ artifactId: "a2", path: "roms/psx/mystery.chd" }] },
    { libraryId: library, platform: null, folder: "roms/Tools", gameId: null, title: null, reason: "Not a console folder; it is left alone.", fileCount: 40, files: [] },
  ],
  summary: [
    { libraryId: library, platform: "psx", consoleFolder: "psx", files: 12, moves: 1, review: 1 },
    { libraryId: library, platform: "snes", consoleFolder: "snes", files: 3, moves: 0, review: 0 },
  ],
};

describe("library organisation", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("shows the plan per console, says nothing moves yet and offers no approval", async () => {
    apiMock.mockImplementation((path: string) => path === undefined ? Promise.resolve(undefined)
      : path === "/system/rom-organisation/plan" ? Promise.resolve(plan) : Promise.reject(new Error(`Unexpected request: ${path}`)));
    render(<LibraryOrganisation />);

    expect(await screen.findByText(/Nothing moves yet\./)).toBeInTheDocument();
    expect(screen.getByText(/moving files will need your approval in a later release/)).toBeInTheDocument();
    expect(screen.getByText(/1 file would move and 1 file would stay for review, across 2 consoles\./)).toBeInTheDocument();
    expect(screen.getByText("12 files · 1 file would move · 1 file for review")).toBeInTheDocument();
    expect(screen.getByText("3 files · already in order")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /approve|move files|apply/i })).not.toBeInTheDocument();

    // Rows render once the console is opened.
    expect(screen.queryByText("roms/psx/Tekken 3/tekken.chd")).not.toBeInTheDocument();
    const psx = screen.getByText("PSX").closest("details")!;
    psx.open = true;
    fireEvent(psx, new Event("toggle"));
    const moves = await within(psx).findByRole("list", { name: "Moves for PSX" });
    expect(within(moves).getByText("roms/PS1/tekken.chd")).toBeInTheDocument();
    expect(within(moves).getByText("roms/psx/Tekken 3/tekken.chd")).toBeInTheDocument();
    expect(within(moves).getByText(/Moves from PS1 to psx/)).toBeInTheDocument();
    const review = within(psx).getByRole("list", { name: "Review for PSX" });
    expect(within(review).getByText("roms/psx/mystery.chd")).toBeInTheDocument();
    expect(within(review).getByText("No game is linked to these files yet.")).toBeInTheDocument();

    // Folders outside the organiser are listed apart.
    expect(screen.getByText("roms/Tools")).toBeInTheDocument();
    expect(screen.getByText("Not a console folder; it is left alone. 40 files.")).toBeInTheDocument();
  });

  it("explains an empty catalog and recovers from a failed load", async () => {
    let attempt = 0;
    apiMock.mockImplementation(() => (attempt++ === 0 ? Promise.reject(new Error("Server unavailable"))
      : Promise.resolve({ ...plan, moves: [], review: [], summary: [] })));
    render(<LibraryOrganisation />);

    expect(await screen.findByText("Server unavailable")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /retry|try again/i }));
    expect(await screen.findByText("No console folders found")).toBeInTheDocument();
  });

  it("is a section of Settings", () => {
    const settings = readFileSync(join(process.cwd(), "src/features/settings/Settings.tsx"), "utf8");
    expect(settings).toContain('["organisation", "Library organisation"]');
    expect(settings).toContain("<LibraryOrganisation />");
  });
});
