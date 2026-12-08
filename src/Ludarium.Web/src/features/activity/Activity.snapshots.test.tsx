// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Activity } from "./Activity";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  apiDownload: vi.fn(),
  bytes: () => "0 B",
}));

const status = (hashedArtifacts: number) => ({
  hashedArtifacts,
  presentArtifacts: 12,
});

describe("Activity integrity snapshots", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("blocks an empty integrity baseline and names the scan prerequisite", async () => {
    apiMock.mockImplementation((path: string) => path === undefined
      ? Promise.resolve(undefined)
      : path === "/snapshots"
      ? Promise.resolve([])
      : path === "/system/status"
        ? Promise.resolve(status(0))
        : Promise.reject(new Error(`Unexpected request: ${path}`)));

    render(<Activity section="snapshots" />);

    expect(await screen.findByText("No hashed files yet.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Create snapshot" })).toBeDisabled();
    expect(screen.getByRole("link", { name: "Open scans" })).toHaveAttribute("href", "#Activity?view=scans");
  });

  it("allows a hashed baseline and surfaces a server-side race refusal", async () => {
    apiMock.mockImplementation((path: string, options?: { method?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/snapshots" && options?.method === "POST")
        return Promise.reject(new Error("Run an integrity scan first."));
      if (path === "/snapshots") return Promise.resolve([]);
      if (path === "/system/status") return Promise.resolve(status(1));
      return Promise.reject(new Error(`Unexpected request: ${path}`));
    });

    render(<Activity section="snapshots" />);
    const button = await screen.findByRole("button", { name: "Create snapshot" });
    expect(button).toBeEnabled();
    fireEvent.change(screen.getByLabelText("Snapshot name"), { target: { value: "baseline" } });
    fireEvent.click(button);
    expect(await screen.findByText(/Run an integrity scan first/)).toBeInTheDocument();
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/snapshots", expect.objectContaining({ method: "POST" })));
  });
});
