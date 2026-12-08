// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { EmulatorSettings } from "./EmulatorSettings";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  platformName: (value: string) => value.toUpperCase(),
}));

const overview = {
  options: [{ key: "rewindEnabled", label: "Rewind", help: "Steps back.", values: [{ value: "enabled", label: "On" }, { value: "disabled", label: "Off" }] }],
  platforms: [
    { platform: "snes", emulator: "Ludarium EmulatorJS", configurable: true, values: {}, version: 0 },
    { platform: "ps2", emulator: "Ludarium Play!.js", configurable: false, values: {}, version: 0 },
  ],
};

describe("Emulator settings", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("saves a platform with the version it loaded and names the fixed players", async () => {
    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) =>
      path === "/system/emulators" ? Promise.resolve([])
        : options?.method === "PUT"
          ? Promise.resolve({ ...overview.platforms[0], values: JSON.parse(options.body!).values, version: 1 })
          : Promise.resolve(overview));
    render(<EmulatorSettings />);

    const select = await screen.findByLabelText(/Rewind/);
    expect(screen.getByText(/PS2 use a dedicated player/)).toBeInTheDocument();
    expect(screen.getByText("Emulator defaults")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Save" })).toBeDisabled();
    fireEvent.change(select, { target: { value: "disabled" } });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));

    await waitFor(() => expect(screen.getByRole("status")).toHaveTextContent(/next time a game starts/));
    expect(screen.getByText("1 setting changed")).toBeInTheDocument();
    const [path, options] = apiMock.mock.calls.find((call) => call[1]?.method === "PUT")!;
    expect(path).toBe("/emulator-settings/platforms/snes");
    expect(JSON.parse(options.body)).toEqual({ values: { rewindEnabled: "disabled" }, expectedVersion: 0 });
  });

  it("names each emulator's version and says when a separate one is not deployed", async () => {
    apiMock.mockImplementation((path: string) => path === "/system/emulators" ? Promise.resolve([
      { key: "emulatorjs", name: "EmulatorJS", version: "4.2.3", source: "https://example.test/ejs", platforms: ["snes"], sidecar: false, available: true },
      { key: "dolphin", name: "Dolphin", version: "sha256:f18ec24d55266daab9a4", source: "https://example.test/d", platforms: ["wii"], sidecar: true, available: false },
    ]) : Promise.resolve(overview));
    render(<EmulatorSettings />);

    expect(await screen.findByText("EmulatorJS")).toBeInTheDocument();
    expect(screen.getByText("4.2.3")).toBeInTheDocument();
    expect(screen.getByText("f18ec24d55")).toBeInTheDocument();
    expect(screen.getByText("Separate container, not deployed")).toBeInTheDocument();
  });

  const installed = [
    { key: "eden", name: "Eden", version: "sha256:f18ec24d55266daab9a4", source: "https://example.test/e", platforms: ["switch"], sidecar: true, available: true },
    { key: "playjs", name: "Play!", version: "d44bfa1814b7", source: "https://example.test/p", platforms: ["ps2"], sidecar: false, available: true },
  ];
  const updates = (pullRequests: boolean, request?: object) => ({
    configured: true, checked: true, pullRequests, checkedAt: "2026-11-19T10:00:00+00:00",
    components: {
      eden: { latest: "v0.2.1-ls37", updateAvailable: true, error: null, request: request ?? null },
      playjs: { latest: "d44bfa1814b7", updateAvailable: false, error: null, request: null },
    },
  });
  const serve = (update: object, onPost?: () => unknown) => apiMock.mockImplementation((path: string, options?: { method?: string }) =>
    path === "/system/emulators" ? Promise.resolve(installed)
      : path === "/system/emulator-updates" ? Promise.resolve(update)
        : options?.method === "POST" ? Promise.resolve(onPost?.())
          : Promise.resolve(overview));

  it("shows a newer version and prepares its update as a pull request", async () => {
    let current: object = updates(true);
    serve(current, () => { current = updates(true, { state: "requested", pullRequest: null, message: null, at: null }); return null; });
    apiMock.mockImplementation((path: string, options?: { method?: string }) =>
      path === "/system/emulators" ? Promise.resolve(installed)
        : path === "/system/emulator-updates" ? Promise.resolve(current)
          : options?.method === "POST" ? Promise.resolve((current = updates(true, { state: "requested", pullRequest: null, message: null, at: null }), null))
            : Promise.resolve(overview));
    render(<EmulatorSettings />);

    expect(await screen.findByText("v0.2.1-ls37 available")).toBeInTheDocument();
    expect(screen.getByText("Up to date")).toBeInTheDocument();
    expect(screen.getByText(/Checked/)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Prepare update for Eden" }));

    await waitFor(() => expect(apiMock.mock.calls.some(([path, options]) =>
      path === "/system/emulators/eden/update-request" && options?.method === "POST")).toBe(true));
    expect(await screen.findByText("Preparing the pull request…")).toBeInTheDocument();
  });

  it("links the pull request once the updater has opened it", async () => {
    serve(updates(true, { state: "opened", pullRequest: "http://gitea.test/Jens/Ludarium/pulls/49", message: null, at: "2026-11-19T11:00:00+00:00" }));
    render(<EmulatorSettings />);

    expect(await screen.findByRole("link", { name: "Pull request opened" })).toHaveAttribute("href", "http://gitea.test/Jens/Ludarium/pulls/49");
    expect(screen.queryByRole("button", { name: "Prepare update for Eden" })).not.toBeInTheDocument();
  });

  it("says what is missing when the updater cannot open pull requests", async () => {
    serve(updates(false));
    render(<EmulatorSettings />);

    expect(await screen.findByText("v0.2.1-ls37 available")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Prepare update for Eden" })).not.toBeInTheDocument();
    expect(screen.getByText(/needs its Gitea token/)).toBeInTheDocument();
  });

  it("offers a retry when loading fails", async () => {
    apiMock.mockImplementation((path: string) => path === "/emulator-settings" ? Promise.reject(new Error("offline")) : Promise.resolve([]));
    render(<EmulatorSettings />);
    expect(await screen.findByText("Emulator settings couldn’t be loaded")).toBeInTheDocument();
  });
});
