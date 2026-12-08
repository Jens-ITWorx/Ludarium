import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Game, NativeRemotePlayerSession } from "../../api/types";
import { ApiError } from "../../api/client";
import { NativeRemotePlayer } from "./NativeRemotePlayer";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../api/client")>()),
  api: (...args: unknown[]) => apiMock(...args),
  bytes: (value: number) => `${value} B`,
}));

const game = { id: "game-1", title: "Switch Fixture" } as Game;

const edenSession: NativeRemotePlayerSession = {
  id: "session-1",
  gameId: game.id,
  player: "switch",
  emulator: "Eden",
  platform: "switch",
  launchUrl: "about:blank#switch-player",
  externalUrl: "https://player.example.test/switch-player/",
  createdAt: "2026-08-12T00:00:00Z",
  expiresAt: "2026-08-12T08:00:00Z",
  exactGameLaunch: true,
  saveMode: "native-persistent",
};

const dolphinSession: NativeRemotePlayerSession = {
  ...edenSession,
  id: "session-2",
  player: "dolphin",
  emulator: "Dolphin",
  platform: "wii",
  launchUrl: "about:blank#dolphin-player",
  externalUrl: null,
  saveMode: "native-and-savestate-persistent",
};

function renderPlayer(session: NativeRemotePlayerSession, options: { savestates?: boolean; vaultBacked?: boolean } = {}) {
  return render(<NativeRemotePlayer
    game={session === edenSession ? game : { ...game, title: "Synthetic Wii" }}
    session={session}
    savestates={options.savestates ?? false}
    vaultBacked={options.vaultBacked ?? false}
    onExit={() => undefined}
  />);
}

describe("NativeRemotePlayer", () => {
  afterEach(() => {
    cleanup();
    vi.useRealTimers();
    apiMock.mockReset();
  });

  it("reports an untracked iframe load as opened", () => {
    renderPlayer(edenSession);

    fireEvent.load(screen.getByTitle("Switch Fixture — embedded Eden player"));

    expect(screen.getByRole("status")).toHaveTextContent("Player opened");
    expect(screen.queryByText("Preparing Eden")).not.toBeInTheDocument();
    expect(screen.getByText(/launched directly in Eden/)).toBeInTheDocument();
  });

  it("tracks the Switch 2 stream separately from frame load and can reload after a disconnect", async () => {
    vi.useFakeTimers();
    apiMock.mockResolvedValueOnce({ connected: false })
      .mockResolvedValueOnce({ connected: true })
      .mockResolvedValueOnce({ connected: false })
      .mockRejectedValueOnce(new ApiError("Session ended", 404));
    renderPlayer({ ...edenSession, player: "switch2", emulator: "Eglantine" });
    await act(async () => undefined);
    const frame = screen.getByTitle(/embedded Eglantine player/);
    fireEvent.load(frame);
    expect(screen.getByRole("status")).toHaveTextContent("Waiting for the stream");

    await act(() => vi.advanceTimersByTimeAsync(4_000));
    expect(screen.getByRole("status")).toHaveTextContent("Stream connected");
    await act(() => vi.advanceTimersByTimeAsync(4_000));
    expect(screen.getByRole("status")).toHaveTextContent("Stream disconnected");
    fireEvent.click(screen.getByRole("button", { name: "Reload player" }));
    expect(screen.getByTitle(/embedded Eglantine player/)).not.toBe(frame);

    await act(() => vi.advanceTimersByTimeAsync(4_000));
    expect(screen.getByRole("status")).toHaveTextContent("Session ended");
  });

  it("stops blocking the player when a cross-origin load event is delayed", () => {
    vi.useFakeTimers();
    renderPlayer(edenSession);

    act(() => vi.advanceTimersByTime(8_000));

    expect(screen.getByRole("status")).toHaveTextContent("Player opened");
    expect(screen.getByRole("button", { name: "Reload player" })).toBeInTheDocument();
  });

  // This recovery used to exist only for Eden, so a Dolphin session could stall on "Connecting…".
  it("recovers a delayed load for every player, not only Eden", () => {
    vi.useFakeTimers();
    renderPlayer(dolphinSession, { savestates: true });

    act(() => vi.advanceTimersByTime(8_000));

    expect(screen.getByRole("status")).toHaveTextContent("Player opened");
    expect(screen.getByRole("button", { name: "Reload player" })).toBeInTheDocument();
  });

  it("shows when the capability expires", () => {
    renderPlayer(edenSession);
    expect(screen.getByText(/session expires/)).toBeInTheDocument();
  });

  it("offers state controls only where the runtime exposes them", () => {
    renderPlayer(dolphinSession, { savestates: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));

    expect(screen.getByRole("button", { name: "Save state" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Load state" })).toBeInTheDocument();
    expect(screen.getByText(/source image is never modified/i)).toBeInTheDocument();
  });

  it("explains real controls and unsupported savestates", () => {
    renderPlayer(edenSession);
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));

    expect(screen.getByLabelText("Eden player controls")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Save state" })).not.toBeInTheDocument();
    expect(screen.getByText(/Native in-game saves persist automatically/)).toBeInTheDocument();
    expect(screen.getByText(/does not expose portable emulator savestates/)).toBeInTheDocument();
  });

  // A control failure has to be announced assertively; one of the two players used to use role=status.
  it("announces a failed control action as an alert", async () => {
    apiMock.mockRejectedValue(new Error("The controller rejected the request."));
    renderPlayer(dolphinSession, { savestates: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));
    fireEvent.click(screen.getByRole("button", { name: "Save state" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("The controller rejected the request.");
  });

  it("captures save data into the vault when the runtime supports it", async () => {
    apiMock.mockImplementation((_path: string, options?: { method?: string }) =>
      options?.method === "POST"
        ? Promise.resolve({ id: "rev-2", sequence: 2, sha256: "b".repeat(64), length: 1024 })
        : Promise.resolve({ entryId: "entry", revisionCount: 0, revisions: [] }));
    renderPlayer(dolphinSession, { savestates: true, vaultBacked: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));
    fireEvent.click(screen.getByRole("button", { name: "Capture save data to the vault" }));

    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/games/game-1/dolphin-save-data", { method: "POST" }));
    expect(await screen.findByText(/captured as a new vault revision/)).toBeInTheDocument();
  });

  // A capture taken mid-session sees only what the emulator has already written to disk.
  it("says so when a capture was taken while the title was running", async () => {
    apiMock.mockImplementation((_path: string, options?: { method?: string }) =>
      options?.method === "POST"
        ? Promise.resolve({ id: "rev-3", sequence: 3, sha256: "c".repeat(64), length: 1024, capturedWhileRunning: true })
        : Promise.resolve({ entryId: "entry", revisionCount: 0, revisions: [] }));
    renderPlayer(dolphinSession, { savestates: true, vaultBacked: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));
    fireEvent.click(screen.getByRole("button", { name: "Capture save data to the vault" }));

    expect(await screen.findByText(/Save in-game first for a certain restore point/)).toBeInTheDocument();
  });

  it("offers the stored restore points and restores the chosen one", async () => {
    apiMock.mockImplementation((_path: string, options?: { method?: string }) => {
      if (options?.method === "POST") return Promise.resolve({ id: "rev-1", sequence: 1, sha256: "a".repeat(64), length: 2048 });
      return Promise.resolve({
        entryId: "entry",
        revisionCount: 2,
        revisions: [
          { id: "rev-2", sequence: 2, length: 2048, sha256: "b".repeat(64), createdAt: "2026-08-20T10:00:00Z", current: true },
          { id: "rev-1", sequence: 1, length: 1024, sha256: "a".repeat(64), createdAt: "2026-08-19T10:00:00Z", current: false },
        ],
      });
    });
    renderPlayer(dolphinSession, { savestates: true, vaultBacked: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));

    const list = await screen.findByRole("list", { name: "Dolphin save data restore points" });
    expect(within(list).getByText("Revision 2 · latest")).toBeInTheDocument();
    fireEvent.click(within(list).getAllByRole("button", { name: "Restore" })[1]);

    await waitFor(() => expect(apiMock).toHaveBeenCalledWith(
      "/games/game-1/dolphin-save-data/restore?revisionId=rev-1", { method: "POST" }));
    expect(await screen.findByText(/Restored revision 1/)).toBeInTheDocument();
  });

  it("does not query the vault for a runtime that cannot transfer save data", () => {
    apiMock.mockResolvedValue(undefined);
    renderPlayer(dolphinSession, { savestates: true, vaultBacked: false });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));

    expect(apiMock).not.toHaveBeenCalled();
    expect(screen.queryByRole("list", { name: /restore points/ })).not.toBeInTheDocument();
  });

  it("hides the vault capture when the runtime cannot transfer save data", () => {
    renderPlayer(dolphinSession, { savestates: true, vaultBacked: false });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));

    expect(screen.queryByRole("button", { name: "Capture save data to the vault" })).not.toBeInTheDocument();
  });

  it("addresses the session's own player when sending an action", async () => {
    apiMock.mockResolvedValue(undefined);
    renderPlayer(dolphinSession, { savestates: true });
    fireEvent.click(screen.getByRole("button", { name: "Controls" }));
    fireEvent.click(screen.getByRole("button", { name: "Pause" }));

    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/dolphin-player-sessions/session-2/actions", {
      method: "POST",
      body: JSON.stringify({ action: "pause-resume" }),
    }));
  });
});
