// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Activity } from "./Activity";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  apiDownload: vi.fn(),
  bytes: () => "0 B",
}));

const scan = (state: string) => ({
  id: "scan-1", libraryId: "library-1", mode: "Quick", state, stage: "Inventory", itemsCompleted: 1, itemsTotal: 4,
  bytesCompleted: 0, newItems: 0, changedItems: 0, movedItems: 0, deletedItems: 0, createdAt: "2026-08-23T18:00:00Z",
  startedAt: "2026-08-23T18:00:00Z", finishedAt: state === "Completed" ? "2026-08-23T18:01:00Z" : null, error: null,
});
const library = { id: "library-1", name: "Handhelds", enabled: true, isAvailable: true, isReadOnly: true, hasEntries: true };

function serve({ scans = [] as unknown[], libraries = [library], defaultScanMode = "Quick", health = [] as unknown[], status = {} as Record<string, unknown> } = {}) {
  apiMock.mockImplementation((path: string) => {
    if (path === "/scans") return Promise.resolve(scans);
    if (path === "/libraries") return Promise.resolve(libraries);
    if (path === "/libraries/health") return Promise.resolve(health);
    if (path === "/jobs") return Promise.resolve([]);
    if (path === "/system/status") return Promise.resolve({ hashedArtifacts: 1, presentArtifacts: 1, activeScans: 0, ...status });
    if (path === "/system/settings") return Promise.resolve({ defaultScanMode });
    return Promise.reject(new Error(`Unexpected request: ${path}`));
  });
}
const scanPolls = () => apiMock.mock.calls.filter(([path]) => path === "/scans").length;
const flush = async () => { await act(async () => { await Promise.resolve(); }); };

describe("Activity live updates", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    apiMock.mockReset();
    Object.defineProperty(document, "visibilityState", { configurable: true, value: "visible" });
  });
  afterEach(() => {
    cleanup();
    vi.useRealTimers();
  });

  it("polls every two seconds while a scan runs", async () => {
    serve({ scans: [scan("Processing")] });
    render(<Activity section="scans" />);
    await flush();
    expect(scanPolls()).toBe(1);
    await act(async () => { await vi.advanceTimersByTimeAsync(2_000); });
    expect(scanPolls()).toBe(2);
  });

  it("backs off to a slow heartbeat when nothing is running", async () => {
    serve({ scans: [scan("Completed")] });
    render(<Activity section="scans" />);
    await flush();
    await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
    expect(scanPolls()).toBe(1);
    await act(async () => { await vi.advanceTimersByTimeAsync(20_000); });
    expect(scanPolls()).toBe(2);
  });

  it("pauses while the tab is hidden and refreshes when it returns", async () => {
    serve({ scans: [scan("Processing")] });
    render(<Activity section="scans" />);
    await flush();
    Object.defineProperty(document, "visibilityState", { configurable: true, value: "hidden" });
    document.dispatchEvent(new Event("visibilitychange"));
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); });
    expect(scanPolls()).toBe(1);
    Object.defineProperty(document, "visibilityState", { configurable: true, value: "visible" });
    await act(async () => { document.dispatchEvent(new Event("visibilitychange")); await Promise.resolve(); });
    expect(scanPolls()).toBe(2);
  });

  it("starts from the default scan type chosen in Settings", async () => {
    serve({ defaultScanMode: "Integrity" });
    render(<Activity section="scans" />);
    await flush();
    await flush();
    expect(screen.getByLabelText("Scan type")).toHaveValue("Integrity");
  });

  it("explains pruned history instead of claiming nothing was ever scanned", async () => {
    serve({ health: [{ libraryId: "library-1", lastFullScan: "2026-08-22T18:00:00Z", lastIncrementalScan: null }] });
    render(<Activity section="scans" />);
    await flush();
    expect(screen.getByRole("heading", { name: "No recent scan records" })).toBeInTheDocument();
    expect(screen.getByText(/Older scans were pruned/)).toBeInTheDocument();
    // The empty state belongs to Recent scans, after the coverage section.
    const recent = screen.getByRole("heading", { name: "Recent scans" });
    const coverage = screen.getByRole("heading", { name: "Scan coverage" });
    expect(coverage.compareDocumentPosition(recent) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("shows recorded hashes per source and keeps dormant work out of the active backlog action", async () => {
    serve({
      libraries: [library, { ...library, id: "archive", name: "Cold archive", enabled: false }],
      health: [
        { libraryId: library.id, artifacts: 3, hashedArtifacts: 1, unhashedBytes: 120, lastIntegrityScan: "2026-08-22T18:00:00Z" },
        { libraryId: "archive", artifacts: 20, hashedArtifacts: 4, unhashedBytes: 900, lastIntegrityScan: null },
      ],
    });
    render(<Activity section="scans" />);
    await flush();
    expect(screen.getByText("1 of 3 present files have a recorded SHA-256.")).toBeInTheDocument();
    expect(screen.getByText("4 of 20 present files have a recorded SHA-256.")).toBeInTheDocument();
    expect(screen.getByText("Dormant")).toBeInTheDocument();
    expect(screen.getByText(/Integrity checked /)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Manage hash backlog" })).toHaveAttribute("href", "#Settings?view=scanning");
    expect(apiMock.mock.calls.every(([, options]) => options?.method !== "POST")).toBe(true);
  });
});

describe("Activity progress accessibility", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    apiMock.mockReset();
    Object.defineProperty(document, "visibilityState", { configurable: true, value: "visible" });
  });
  afterEach(() => {
    cleanup();
    vi.useRealTimers();
  });

  it("exposes a running scan as a progress bar with its stage in visible text and announces only the stage", async () => {
    serve({ scans: [{ ...scan("Processing"), stage: "Hashing", itemsCompleted: 420, itemsTotal: 1300 }] });
    render(<Activity section="scans" />);
    await flush();
    await flush();

    const bar = screen.getByRole("progressbar", { name: "Handhelds scan progress" });
    expect(bar).toHaveAttribute("aria-valuenow", "32");
    expect(bar).toHaveAttribute("aria-valuemin", "0");
    expect(bar).toHaveAttribute("aria-valuemax", "100");
    expect(screen.getByText("420 of 1,300 · Hashing")).toBeInTheDocument();
    expect(screen.getByText("Handhelds scan: Hashing")).toHaveAttribute("role", "status");
  });

  it("describes a progress bar whose total is not known yet", async () => {
    serve({ scans: [{ ...scan("Discovering"), stage: "Discovering", itemsCompleted: 12, itemsTotal: null }] });
    render(<Activity section="scans" />);
    await flush();
    await flush();

    const bar = screen.getByRole("progressbar", { name: "Handhelds scan progress" });
    expect(bar).not.toHaveAttribute("aria-valuenow");
    expect(bar).toHaveAttribute("aria-valuetext", "12 processed, total not yet known");
  });
});
