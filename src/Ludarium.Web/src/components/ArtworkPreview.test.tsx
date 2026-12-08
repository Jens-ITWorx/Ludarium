// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, render, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ArtworkPreview } from "./ArtworkPreview";

const { apiBlobMock } = vi.hoisted(() => ({ apiBlobMock: vi.fn() }));
vi.mock("../api/client", () => ({
  apiBlob: (path: string, signal?: AbortSignal) => apiBlobMock(path, signal),
}));

describe("ArtworkPreview retail geometry", () => {
  beforeEach(() => {
    vi.stubGlobal("IntersectionObserver", undefined);
    apiBlobMock.mockReset().mockResolvedValue(null);
  });
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("uses platform-scoped artwork and exposes the shared retail profile", async () => {
    const { container } = render(<ArtworkPreview gameId="game-1" title="Lumines" platform=" PSVita " />);

    const preview = container.querySelector(".artwork-preview");
    expect(preview).toHaveClass("retail-cover");
    expect(preview).toHaveAttribute("data-platform", "psvita");
    await waitFor(() => expect(apiBlobMock).toHaveBeenCalledWith(
      "/games/game-1/artwork?platform=psvita",
      expect.any(AbortSignal),
    ));
  });

  it("leaves geometry and the artwork request unscoped when platform evidence is absent", async () => {
    const { container } = render(<ArtworkPreview gameId="game-2" title="Unknown archive game" />);

    expect(container.querySelector(".artwork-preview")).not.toHaveAttribute("data-platform");
    await waitFor(() => expect(apiBlobMock).toHaveBeenCalledWith(
      "/games/game-2/artwork",
      expect.any(AbortSignal),
    ));
  });
});
