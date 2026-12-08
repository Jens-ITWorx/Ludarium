// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Activity } from "./activity/Activity";
import { Attention } from "./attention/Attention";
import { Settings } from "./settings/Settings";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  apiUpload: vi.fn(),
  bytes: () => "1 B",
  platformName: (value: string) => value,
}));

describe("operational recovery states", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("replaces a failed Activity spinner with an actionable retry", async () => {
    apiMock.mockRejectedValueOnce(new Error("Activity service unavailable"));
    render(<Activity section="scans" />);

    expect(await screen.findByText("Activity couldn’t be loaded")).toBeInTheDocument();
    expect(screen.getByText("Activity service unavailable")).toBeInTheDocument();

    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/scans" || path === "/libraries" || path === "/libraries/health" || path === "/jobs") return Promise.resolve([]);
      if (path === "/system/status") return Promise.resolve({ hashedArtifacts: 0, presentArtifacts: 0 });
      throw new Error(`Unexpected request: ${path}`);
    });
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    expect(await screen.findByRole("heading", { name: "Scan all libraries" })).toBeInTheDocument();
  });

  it("offers retry when Attention cannot load its first evidence set", async () => {
    apiMock.mockRejectedValueOnce(new Error("Evidence service unavailable"));
    render(<Attention section="decisions" refreshStatus={vi.fn()} />);

    expect(await screen.findByText("Attention couldn’t be loaded")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Try again" })).toBeInTheDocument();
  });

  it("offers retry inside a failed Settings section", async () => {
    apiMock.mockRejectedValueOnce(new Error("Capability service unavailable"));
    render(<Settings section="advanced" />);

    expect(await screen.findByText("Advanced capabilities couldn’t be loaded")).toBeInTheDocument();
    apiMock.mockResolvedValueOnce({ sourceMutation: false, executableLaunch: false, telemetry: false, formats: [] });
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    await waitFor(() => expect(screen.getByText("Source mutation")).toBeInTheDocument());
  });
});
