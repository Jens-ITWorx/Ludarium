import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BrowserPlaySession, Game } from "../../api/types";
import { BrowserPlayer } from "./BrowserPlayer";

vi.mock("../../api/client", () => ({ platformName: (platform: string) => platform.toUpperCase() }));

const game = { id: "game-1", title: "Synthetic PSP" } as Game;
const session: BrowserPlaySession = {
  id: "session-1",
  gameId: game.id,
  state: "Ready",
  platform: "psp",
  emulator: "Ludarium EmulatorJS",
  core: "ppsspp",
  launchUrl: "about:blank#token=secret",
  createdAt: "2026-08-28T00:00:00Z",
  expiresAt: "2026-08-28T02:00:00Z",
  endedAt: null,
  errorCode: null,
  errorMessage: null,
};

describe("BrowserPlayer", () => {
  afterEach(cleanup);

  it("hands threaded PSP playback off to an isolated top-level page", () => {
    render(<BrowserPlayer game={game} session={session} onExit={() => undefined} />);

    expect(screen.queryByTitle(/Synthetic PSP/)).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Open player fullscreen" })).not.toBeInTheDocument();
    expect(screen.getByRole("status")).toHaveTextContent("threaded WebAssembly");
    const link = screen.getByRole("link", { name: "Open PSP player" });
    expect(link).toHaveAttribute("href", session.launchUrl);
    expect(link).toHaveAttribute("target", "_blank");
  });

  it("keeps non-threaded ROM cores embedded", () => {
    const nesSession = { ...session, platform: "nes", core: "fceumm" };
    render(<BrowserPlayer game={{ ...game, title: "Synthetic NES" }} session={nesSession} onExit={() => undefined} />);

    const player = screen.getByTitle("Synthetic NES — Ludarium EmulatorJS");
    expect(player).toHaveAttribute("src", nesSession.launchUrl);
    expect(screen.getByRole("status")).toHaveTextContent("Starting Ludarium EmulatorJS");
    fireEvent.load(player);
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });
});
