// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Settings } from "./Settings";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  apiUpload: vi.fn(),
  bytes: (value: number) => `${value} B`,
  platformName: (value: string) => value,
}));

const settings = {
  reviewRetentionDays: 180, auditRetentionDays: 365, exportRetentionDays: 30, defaultPageSize: 50, defaultScanMode: "Quick",
  backupIntervalHours: 24, backupRetentionCount: 7, hashBacklogEnabled: true, hashRateMegabytesPerSecond: 40,
  maintenanceWindowStartHour: 1, maintenanceWindowEndHour: 7, version: 3, updatedAt: "2026-10-22T19:00:00Z",
};

describe("maintenance settings", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  it("explains how to enable backups when no location is mounted", async () => {
    apiMock.mockImplementation((path: string) =>
      Promise.resolve(path === "/system/settings" ? settings : { enabled: false, directory: null, items: [] }));
    render(<Settings section="backups" />);

    expect(await screen.findByText("No backup location is configured")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Back up now" })).not.toBeInTheDocument();
  });

  it("lists verified backups newest first and starts one on demand", async () => {
    apiMock.mockImplementation((path: string, options?: { method?: string }) => {
      if (path === "/system/settings") return Promise.resolve(settings);
      if (path === "/system/backups" && options?.method === "POST") return Promise.resolve({ id: "job" });
      return Promise.resolve({
        enabled: true, directory: "/app/backups", items: [
          { name: "ludarium-20261022T010000Z.dump", size: 4400000, createdAt: "2026-10-22T01:00:00Z", sha256: "a".repeat(64) },
          { name: "ludarium-20261021T010000Z.dump", size: 4300000, createdAt: "2026-10-21T01:00:00Z", sha256: null },
        ],
      });
    });
    render(<Settings section="backups" />);

    expect(await screen.findByText(/ludarium-20261022T010000Z\.dump · 4400000 B · SHA-256 aaaaaaaaaaaa…/)).toBeInTheDocument();
    expect(screen.getByLabelText("Schedule")).toHaveValue("24");
    fireEvent.click(screen.getByRole("button", { name: "Back up now" }));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/system/backups", { method: "POST" }));
    expect(await screen.findByText(/A backup is queued/)).toBeInTheDocument();
  });

  it("shows the hash backlog and saves the maintenance window with the other scanning settings", async () => {
    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) => {
      if (path === "/system/settings" && options?.method === "PUT") return Promise.resolve({ ...settings, ...JSON.parse(options.body!), version: 4 });
      if (path === "/system/settings") return Promise.resolve(settings);
      return Promise.resolve({ files: 1201, bytes: 2000, job: null });
    });
    render(<Settings section="scanning" />);

    expect(await screen.findByText(/1,201 files \(2000 B\) still need a hash\./)).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Window opens"), { target: { value: "23" } });
    fireEvent.click(screen.getByRole("button", { name: "Save scanning settings" }));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/system/settings", expect.objectContaining({ method: "PUT" })));
    const body = JSON.parse(apiMock.mock.calls.find(([path, options]) => path === "/system/settings" && options?.method === "PUT")![1].body);
    expect(body).toMatchObject({ maintenanceWindowStartHour: 23, maintenanceWindowEndHour: 7, hashBacklogEnabled: true, expectedVersion: 3 });
  });
});
