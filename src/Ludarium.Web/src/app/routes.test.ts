import { beforeEach, describe, expect, it } from "vitest";
import { href, openFileDetails, openGameDetails, parseRoute } from "./routes";

describe("route state", () => {
  beforeEach(() => { location.hash = ""; });

  it("round-trips a platform-filtered library route", () => {
    location.hash = `${href("Library", "games")}&platform=ps5`;
    expect(parseRoute()).toMatchObject({ page: "Library", section: "games", filter: "ps5" });
  });

  it("carries the playable-only filter, so Home can link to the games that start", () => {
    location.hash = `${href("Library", "games")}&playable=true`;
    expect(parseRoute()).toMatchObject({ page: "Library", section: "games", playable: true });
    location.hash = href("Library", "games");
    expect(parseRoute().playable).toBe(false);
  });

  it("maps legacy destinations without losing their intent", () => {
    location.hash = "#Review%20Center";
    expect(parseRoute()).toMatchObject({ page: "Attention", section: "decisions" });
  });

  it("preserves the playable shelf context in a game overlay's history entry", () => {
    const shelf = `${href("Library", "games")}&platform=n64&playable=true`;
    history.replaceState(null, "", shelf);
    openGameDetails("test-id", "n64", true);
    expect(parseRoute()).toEqual({ page: "Library", section: "games", id: "test-id", filter: "n64", playable: true });
    expect(history.state).toMatchObject({ ludariumOverlay: "game", ludariumOverlayFrom: shelf });
  });

  it("puts file inspections in history without changing the Windows results workspace", () => {
    const shelf = href("Library", "windows");
    history.replaceState(null, "", shelf);
    openFileDetails("file-id", true);
    expect(parseRoute()).toMatchObject({ page: "Library", section: "windows", id: "file-id" });
    expect(history.state).toMatchObject({ ludariumOverlay: "file", ludariumOverlayFrom: shelf });
  });

  it("routes directly to the wishlist", () => {
    location.hash = href("Wishlist");
    expect(parseRoute()).toMatchObject({ page: "Wishlist", section: "all" });
  });

  it("round-trips a pinned collection deep link", () => {
    location.hash = href("Library", "collections", "11111111-1111-1111-1111-111111111111");
    expect(parseRoute()).toMatchObject({
      page: "Library",
      section: "collections",
      id: "11111111-1111-1111-1111-111111111111",
    });
  });

  it("falls back safely for an unknown route", () => {
    location.hash = "#NotARealPage";
    expect(parseRoute()).toMatchObject({ page: "Home", section: "overview" });
  });
});
