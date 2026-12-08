import { describe, expect, it, vi } from "vitest";
import { readLibraryDensity, readLibraryLayout, saveLibraryPreference } from "./libraryPreferences";

describe("library preferences", () => {
  it("uses safe defaults for missing or invalid persisted values", () => {
    const storage = { getItem: vi.fn().mockReturnValue("unexpected") };
    expect(readLibraryLayout(storage)).toBe("grid");
    expect(readLibraryDensity(storage)).toBe("comfortable");
  });

  it("restores valid layout and density choices", () => {
    expect(readLibraryLayout({ getItem: () => "list" })).toBe("list");
    expect(readLibraryDensity({ getItem: () => "compact" })).toBe("compact");
  });

  it("writes only namespaced preference keys", () => {
    const setItem = vi.fn();
    saveLibraryPreference({ setItem }, "density", "compact");
    expect(setItem).toHaveBeenCalledWith("ludarium.library-density", "compact");
  });
});
