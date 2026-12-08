// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { languageStorageKey, useLocaleDocument } from "../../i18n/locale";
import { Attention } from "./Attention";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({
  api: (path: string, options?: unknown) => apiMock(path, options),
  bytes: () => "1 B",
  platformName: (value: string) => value,
}));

const status = { openReviews: 0, criticalFindings: 0, unknownArtifacts: 0, duplicateBytes: 0 };
const health = { recentFindings: [] };
const review = {
  id: "review-1",
  reason: "Bundle completeness",
  severity: "Warning",
  state: "Deferred",
  payloadJson: "{}",
  createdAt: "2026-08-20T10:00:00Z",
  resolvedAt: null,
  resolution: "Deferred exact review group",
};
const group = {
  key: "group-1",
  category: "incomplete",
  reason: "Bundle completeness",
  severity: "Warning",
  count: 1,
  estimatedBytes: 1024,
  library: "Games",
  platform: "ps5",
  pathPattern: "ps5/example/*",
  oldestAt: "2026-08-20T10:00:00Z",
  newestAt: "2026-08-20T10:00:00Z",
  recommendedAction: "Inspect missing bundle members before resolving.",
  reviewIds: ["review-1"],
};
const groupPage = (items: typeof group[], total = items.length) => ({ items, pageNumber: 1, pageSize: 50, total });
function LocalizedAttention({ section, refreshStatus }: { section: string; refreshStatus: () => void }) {
  useLocaleDocument();
  return <Attention section={section} refreshStatus={refreshStatus} />;
}

describe("Attention review lifecycle", () => {
  beforeEach(() => apiMock.mockReset());
  afterEach(() => {
    cleanup();
    localStorage.removeItem(languageStorageKey);
  });

  it("keeps deferred groups reachable, reopens them atomically and can undo that transition", async () => {
    let deferred = true;
    const refreshStatus = vi.fn();
    apiMock.mockImplementation((path: string, options?: { body?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Deferred&page=1&pageSize=200")
        return Promise.resolve({ items: deferred ? [review] : [], page: 1, pageSize: 200, total: deferred ? 1 : 0 });
      if (path.startsWith("/review-group-items?state=Deferred")) return Promise.resolve(groupPage(deferred ? [group] : []));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      if (path === "/review-groups/reopen") {
        expect(JSON.parse(options?.body ?? "{}")).toMatchObject({ ids: ["review-1"], expectedCount: 1, sourceState: "Deferred" });
        deferred = false;
        return Promise.resolve({ id: "operation-1" });
      }
      if (path === "/review-operations/operation-1/undo") {
        deferred = true;
        return Promise.resolve(undefined);
      }
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="deferred" refreshStatus={refreshStatus} />);
    fireEvent.click(await screen.findByRole("button", { name: /completeness/i }));
    fireEvent.click(screen.getByRole("button", { name: "Return to Needs action" }));

    expect(await screen.findByRole("heading", { name: "Nothing deferred" })).toBeInTheDocument();
    expect(screen.getByText("Decision returned to Needs action.")).toBeInTheDocument();
    expect(refreshStatus).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    expect(await screen.findByRole("button", { name: /completeness/i })).toBeInTheDocument();
    await waitFor(() => expect(refreshStatus).toHaveBeenCalledTimes(2));
  });

  it("shows a recorded outcome but reopens the exact resolved group atomically with undo", async () => {
    let resolved = true;
    const refreshStatus = vi.fn();
    const resolvedReview = {
      ...review,
      state: "Resolved",
      resolvedAt: "2026-08-22T14:30:00Z",
      resolution: "Classified as support content",
    };
    const resolvedGroup = {
      ...group,
      count: 2,
      reviewIds: ["review-1", "review-2"],
      resolvedAt: resolvedReview.resolvedAt,
      resolution: resolvedReview.resolution,
    };
    apiMock.mockImplementation((path: string, options?: { body?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Resolved&page=1&pageSize=200")
        return Promise.resolve({ items: resolved ? [resolvedReview] : [], page: 1, pageSize: 200, total: resolved ? 1 : 0 });
      if (path.startsWith("/review-group-items?state=Resolved")) return Promise.resolve(groupPage(resolved ? [resolvedGroup] : []));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      if (path === "/review-groups/reopen") {
        expect(JSON.parse(options?.body ?? "{}")).toMatchObject({ ids: ["review-1", "review-2"], expectedCount: 2, sourceState: "Resolved" });
        resolved = false;
        return Promise.resolve({ id: "operation-resolved" });
      }
      if (path === "/review-operations/operation-resolved/undo") {
        resolved = true;
        return Promise.resolve(undefined);
      }
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="resolved" refreshStatus={refreshStatus} />);
    fireEvent.click(await screen.findByRole("button", { name: /completeness/i }));

    expect(screen.getByRole("heading", { name: "Recorded outcome" })).toBeInTheDocument();
    expect(screen.getByText("Classified as support content")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Defer" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Accept decision" })).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Reopen decision" }));
    expect(await screen.findByRole("heading", { name: "No resolved decisions yet" })).toBeInTheDocument();
    expect(apiMock.mock.calls.some(([path]) => path === "/review-items/review-1/reopen")).toBe(false);
    expect(screen.getByText("Decision returned to Needs action.")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    expect(await screen.findByRole("button", { name: /completeness/i })).toBeInTheDocument();
    await waitFor(() => expect(refreshStatus).toHaveBeenCalledTimes(2));
  });

  it("locks stale review data and closes its selection while a new category loads", async () => {
    let releaseResolved!: () => void;
    const resolvedGate = new Promise<void>((resolve) => { releaseResolved = resolve; });
    const changedReview = {
      ...review,
      id: "review-resolved",
      reason: "Integrity changed",
      state: "Resolved",
      resolvedAt: "2026-08-22T14:30:00Z",
      resolution: "Accepted after verification",
    };
    const changedGroup = {
      ...group,
      key: "group-resolved",
      category: "changed",
      reason: "Integrity changed",
      reviewIds: ["review-resolved"],
    };
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Deferred&page=1&pageSize=200")
        return Promise.resolve({ items: [review], page: 1, pageSize: 200, total: 1 });
      if (path.startsWith("/review-group-items?state=Deferred")) return Promise.resolve(groupPage([group]));
      if (path === "/review-items?state=Resolved&page=1&pageSize=200")
        return resolvedGate.then(() => ({ items: [changedReview], page: 1, pageSize: 200, total: 1 }));
      if (path.startsWith("/review-group-items?state=Resolved")) return resolvedGate.then(() => groupPage([changedGroup]));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      throw new Error(`Unexpected request: ${path}`);
    });

    const view = render(<Attention section="deferred" refreshStatus={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: /completeness/i }));
    expect(screen.getByRole("dialog")).toBeInTheDocument();

    view.rerender(<Attention section="resolved" refreshStatus={vi.fn()} />);

    expect(screen.getByRole("status")).toHaveTextContent("Loading…");
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(screen.queryByText(/Bundle completeness/)).not.toBeInTheDocument();

    await act(async () => { releaseResolved(); });
    expect(await screen.findByRole("button", { name: /Integrity changed/i })).toBeInTheDocument();
    expect(screen.queryByText(/Bundle completeness/)).not.toBeInTheDocument();
  });

  it("paginates and filters the complete grouped result on the server", async () => {
    const prefixReviews = Array.from({ length: 200 }, (_, index) => ({
      ...review,
      id: `review-${index}`,
      state: "Open",
    }));
    const firstPageGroups = Array.from({ length: 50 }, (_, index) => ({
      ...group,
      key: `group-${index}`,
      reason: `Decision ${index}`,
      reviewIds: [`review-${index}`],
    }));
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Open&page=1&pageSize=200")
        return Promise.resolve({ items: prefixReviews, page: 1, pageSize: 200, total: 201 });
      if (path.startsWith("/review-group-items?state=Open") && path.includes("q=not-in-loaded-prefix"))
        return Promise.resolve(groupPage([], 0));
      if (path.startsWith("/review-group-items?state=Open")) return Promise.resolve(groupPage(firstPageGroups, 501));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="decisions" refreshStatus={vi.fn()} />);

    expect(await screen.findByText(/201 review records in 501 grouped causes./)).toBeInTheDocument();
    expect(screen.getByText("Complete filtered view.")).toBeInTheDocument();
    expect(screen.getByText(/Page 1 of 11 · 501 grouped causes/)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Next" })).toBeEnabled();

    fireEvent.change(screen.getByPlaceholderText("Cause, path or action"), { target: { value: "not-in-loaded-prefix" } });
    expect(await screen.findByRole("heading", { name: "No matching items" })).toBeInTheDocument();
    expect(screen.getByText("Clear or adjust the active filters to see more archive evidence.")).toBeInTheDocument();
  });

  it("translates known review evidence while preserving paths and operator provenance", async () => {
    localStorage.setItem(languageStorageKey, "nl");
    const localizedReview = { ...review, reason: "Incomplete related file group" };
    const localizedGroup = {
      ...group,
      reason: localizedReview.reason,
      recommendedAction: "Verify the companion files with a scan",
    };
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Deferred&page=1&pageSize=200")
        return Promise.resolve({ items: [localizedReview], page: 1, pageSize: 200, total: 1 });
      if (path.startsWith("/review-group-items?state=Deferred")) return Promise.resolve(groupPage([localizedGroup]));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<LocalizedAttention section="deferred" refreshStatus={vi.fn()} />);

    await waitFor(() => expect(screen.getByText("1 item · Onvolledige groep met bijbehorende bestanden")).toBeInTheDocument());
    expect(screen.getByText("ps5/example/* · Controleer de bijbehorende bestanden met een scan")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /Onvolledige groep/ }));
    await waitFor(() => expect(screen.getAllByText("Controleer de bijbehorende bestanden met een scan").length).toBeGreaterThan(0));
    expect(screen.getByText(/Deze actie geldt uitsluitend voor 1 item-id/)).toBeInTheDocument();
    expect(screen.getAllByText(/ps5\/example\/\*/).length).toBeGreaterThan(0);
  });

  it("resolves a non-Unknown group with an optional note after confirmation, with undo", async () => {
    let open = true;
    const refreshStatus = vi.fn();
    const openReview = { ...review, state: "Open", resolution: null };
    apiMock.mockImplementation((path: string, options?: { body?: string }) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path === "/review-items?state=Open&page=1&pageSize=200")
        return Promise.resolve({ items: open ? [openReview] : [], page: 1, pageSize: 200, total: open ? 1 : 0 });
      if (path.startsWith("/review-group-items?state=Open")) return Promise.resolve(groupPage(open ? [group] : []));
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      if (path === "/review-groups/resolve") {
        expect(JSON.parse(options?.body ?? "{}")).toEqual({ ids: ["review-1"], expectedCount: 1, resolution: "Companion files restored by hand" });
        open = false;
        return Promise.resolve({ id: "operation-resolve" });
      }
      if (path === "/review-operations/operation-resolve/undo") {
        open = true;
        return Promise.resolve(undefined);
      }
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="decisions" refreshStatus={refreshStatus} />);
    fireEvent.click(await screen.findByRole("button", { name: /completeness/i }));
    fireEvent.click(screen.getByRole("button", { name: "Resolve group" }));
    // Nothing is sent before the operator confirms.
    expect(apiMock).not.toHaveBeenCalledWith("/review-groups/resolve", expect.anything());
    const dialog = await screen.findByRole("alertdialog", { name: "Resolve this group?" });
    fireEvent.change(within(dialog).getByLabelText("Note (optional)"), { target: { value: "Companion files restored by hand" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "Resolve group" }));

    expect(await screen.findByText("Decision resolved.")).toBeInTheDocument();
    expect(refreshStatus).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Undo" }));
    expect(await screen.findByRole("button", { name: /completeness/i })).toBeInTheDocument();
  });

  it("relies on the server's age filter instead of re-filtering on the oldest record", async () => {
    const longRunning = { ...group, oldestAt: "2020-01-01T00:00:00Z", newestAt: new Date().toISOString() };
    const requested: string[] = [];
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path.startsWith("/review-items?state=Open")) return Promise.resolve({ items: [], page: 1, pageSize: 200, total: 1 });
      if (path.startsWith("/review-group-items?state=Open")) {
        requested.push(path);
        return Promise.resolve(groupPage([longRunning]));
      }
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="decisions" refreshStatus={vi.fn()} />);
    await screen.findByRole("button", { name: /completeness/i });
    fireEvent.change(screen.getByLabelText("Age"), { target: { value: "week" } });
    await waitFor(() => expect(requested.some((path) => new URLSearchParams(path.split("?")[1]).has("since"))).toBe(true));
    // The group's newest record is recent, so the server returned it and it stays listed.
    expect(await screen.findByRole("button", { name: /completeness/i })).toBeInTheDocument();
  });

  it("treats a group page without items as empty instead of failing to render", async () => {
    apiMock.mockImplementation((path: string) => {
      if (path === undefined) return Promise.resolve(undefined);
      if (path.startsWith("/review-items?state=Open")) return Promise.resolve({ page: 1, pageSize: 200, total: 0 });
      if (path.startsWith("/review-group-items?state=Open")) return Promise.resolve({ page: 1, pageSize: 50, total: 0 });
      if (path === "/system/health") return Promise.resolve(health);
      if (path === "/system/status") return Promise.resolve(status);
      throw new Error(`Unexpected request: ${path}`);
    });

    render(<Attention section="decisions" refreshStatus={vi.fn()} />);
    expect(await screen.findByRole("heading", { name: "No actions waiting" })).toBeInTheDocument();
  });
});
