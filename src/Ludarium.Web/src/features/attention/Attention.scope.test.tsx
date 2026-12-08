// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Attention } from "./Attention";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  bytes: (value: number) => `${value} B`,
  platformName: (value: string) => value.toUpperCase(),
}));

const group = {
  key: "group-1", category: "unknown", reason: "Unknown content", severity: "Notice", count: 2, estimatedBytes: 30,
  library: "Games", platform: "3ds", pathPattern: "roms/3ds/Synthetic Leaf/*", oldestAt: "2026-10-20T10:00:00Z",
  newestAt: "2026-10-20T10:00:00Z", recommendedAction: "Classify this path group or add a scoped exclusion rule.", reviewIds: ["r1", "r2"],
};

describe("Attention decision scope and history", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => cleanup());

  function serve(extra: (path: string, options?: { method?: string; body?: string }) => unknown) {
    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path.startsWith("/review-items?")) return Promise.resolve({ items: [], page: 1, pageSize: 200, total: 2 });
      if (path.startsWith("/review-group-items?")) return Promise.resolve({ items: [group], pageNumber: 1, pageSize: 50, total: 1 });
      if (path === "/system/health") return Promise.resolve({ recentFindings: [] });
      if (path === "/system/status") return Promise.resolve({ criticalFindings: 0 });
      const result = extra(path, options);
      if (result !== undefined) return Promise.resolve(result);
      return Promise.reject(new Error(`Unexpected request: ${path}`));
    });
  }

  it("warns about the volume that is short of disk space, and stays quiet otherwise", async () => {
    const volumes = [{ name: "Database", state: "Critical", freeBytes: 1000, totalBytes: 9000 }, { name: "Backups", state: "Ok", freeBytes: 8000, totalBytes: 9000 }];
    serve(() => undefined);
    const base = apiMock.getMockImplementation()!;
    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) =>
      path === "/system/health" ? Promise.resolve({ recentFindings: [], disk: { state: "Critical", volumes } }) : base(path, options));
    render(<Attention section="unknown" refreshStatus={vi.fn()} />);

    expect(await screen.findByText("Disk space is critically low.")).toBeInTheDocument();
    expect(screen.getByText("Database")).toBeInTheDocument();
    expect(screen.queryByText("Backups")).not.toBeInTheDocument();
    cleanup();

    apiMock.mockImplementation((path: string, options?: { method?: string; body?: string }) =>
      path === "/system/health" ? Promise.resolve({ recentFindings: [], disk: { state: "Ok", volumes: [] } }) : base(path, options));
    render(<Attention section="unknown" refreshStatus={vi.fn()} />);
    await screen.findByRole("button", { name: /Unknown content/i });
    expect(screen.queryByText(/Disk space is/)).not.toBeInTheDocument();
  });

  it("asks for title grouping without disabled libraries, and switches on request", async () => {
    serve(() => undefined);
    render(<Attention section="unknown" refreshStatus={vi.fn()} />);
    await screen.findByRole("button", { name: /Unknown content/i });
    const first = apiMock.mock.calls.map(([path]) => String(path)).find((path) => path.startsWith("/review-group-items?"))!;
    expect(first).toContain("grouping=Title");
    expect(first).not.toContain("includeDisabled");

    fireEvent.change(screen.getByLabelText("Group by"), { target: { value: "Folder" } });
    // Changing the grouping reloads the view; the filters return with it.
    fireEvent.click(await screen.findByLabelText("Include disabled libraries"));
    await waitFor(() => expect(apiMock.mock.calls.map(([path]) => String(path)).some((path) =>
      path.includes("grouping=Folder") && path.includes("includeDisabled=true"))).toBe(true));
  });

  it("shows the exact scope of a group before any decision", async () => {
    serve((path, options) => path === "/review-groups/preview"
      ? (expect(JSON.parse(options!.body!)).toEqual({ ids: ["r1", "r2"] }),
        { reviews: 2, artifacts: 2, bytes: 30, libraries: ["Games"], platforms: ["3ds"], samplePaths: ["roms/3ds/Synthetic Leaf/metadata.json"], alreadyResolved: 0 })
      : undefined);
    render(<Attention section="unknown" refreshStatus={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: /Unknown content/i }));

    expect(await screen.findByText("2 reviews · 2 files · 30 B · Games · 3DS")).toBeInTheDocument();
    expect(screen.getByText("roms/3ds/Synthetic Leaf/metadata.json")).toBeInTheDocument();
    expect(screen.getByText("and 1 more")).toBeInTheDocument();
  });

  it("lists recent bulk decisions and undoes one that is still active", async () => {
    let undone = false;
    serve((path) => {
      if (path === "/review-operations?limit=20") return [
        { id: "op-1", resolution: "Classified as support content", actor: "local-admin", createdAt: "2026-10-22T20:00:00Z", undoneAt: undone ? "2026-10-22T21:00:00Z" : null, bulkAction: "ClassifySupportContent", scopePattern: "roms/3ds/*", reviews: 27 },
      ];
      if (path === "/review-operations/op-1/undo") { undone = true; return {}; }
      return undefined;
    });
    render(<Attention section="unknown" refreshStatus={vi.fn()} />);
    await screen.findByRole("button", { name: /Unknown content/i });
    const history = screen.getByText("Recent bulk decisions").closest("details")!;
    history.open = true;
    fireEvent(history, new Event("toggle"));

    expect(await screen.findByText("roms/3ds/*")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/review-operations/op-1/undo", { method: "POST" }));
    expect(await screen.findByText(/undone/)).toBeInTheDocument();
  });
});
