// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { GlobalSearch } from "./GlobalSearch";

const { apiMock, apiBlobMock } = vi.hoisted(() => ({ apiMock: vi.fn(), apiBlobMock: vi.fn() }));
vi.mock("../api/client", () => ({
  api: (path: string) => apiMock(path),
  apiBlob: (path: string, signal?: AbortSignal) => apiBlobMock(path, signal),
  platformName: (platform: string | null) => platform ?? "Unknown",
}));

describe("GlobalSearch cover geometry", () => {
  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    apiBlobMock.mockReset().mockResolvedValue(null);
    apiMock.mockReset().mockImplementation((path: string) => {
      if (path === "/platforms") return Promise.resolve([]);
      if (path.startsWith("/games?q=")) return Promise.resolve({
        items: [
          { id: "game-vita", title: "Lumines", createdAt: "2026-01-01", version: 1, origin: "Scan" },
          { id: "game-mixed", title: "Shared release", createdAt: "2026-01-01", version: 1, origin: "Scan" },
        ],
        page: 1,
        pageSize: 8,
        total: 2,
      });
      if (path.startsWith("/artifacts?q=")) return Promise.resolve({ items: [], page: 1, pageSize: 8, total: 0 });
      if (path === "/releases?ids=game-vita,game-mixed") return Promise.resolve([
        { id: "vita-release", gameId: "game-vita", title: "Lumines", platform: "psvita" },
        { id: "pc-release", gameId: "game-mixed", title: "Shared release", platform: "windows" },
        { id: "ps-release", gameId: "game-mixed", title: "Shared release", platform: "ps5" },
      ]);
      throw new Error(`Unexpected API request: ${path}`);
    });
  });
  afterEach(() => cleanup());

  it("profiles a unique release platform and leaves a mixed-platform result unprofiled", async () => {
    render(<GlobalSearch open onClose={vi.fn()} />);
    fireEvent.change(screen.getByRole("combobox"), { target: { value: "re" } });

    const vitaOption = (await screen.findByText("Lumines")).closest('[role="option"]');
    const mixedOption = screen.getByText("Shared release").closest('[role="option"]');
    expect(vitaOption?.querySelector(".result-cover")).toHaveAttribute("data-platform", "psvita");
    expect(mixedOption?.querySelector(".result-cover")).not.toHaveAttribute("data-platform");
    expect(screen.getByText("Game · psvita")).toBeInTheDocument();

    await waitFor(() => {
      expect(apiBlobMock).toHaveBeenCalledWith("/games/game-vita/artwork?platform=psvita", expect.anything());
      expect(apiBlobMock).toHaveBeenCalledWith("/games/game-mixed/artwork", expect.anything());
    });
  });

  it("keeps the query and retries after a search endpoint fails", async () => {
    apiMock.mockImplementationOnce(() => Promise.reject(new Error("Service unavailable")));
    const close = vi.fn();
    render(<GlobalSearch open onClose={close} />);
    const input = screen.getByRole("combobox");
    fireEvent.change(input, { target: { value: "Lumines" } });
    expect(await screen.findByRole("alert")).toHaveTextContent("Search is temporarily unavailable");
    expect(input).toHaveValue("Lumines");
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("option", { name: /Lumines/ })).toBeVisible();
    fireEvent.click(screen.getByRole("button", { name: "Close search" }));
    expect(close).toHaveBeenCalledOnce();
  });
});
