// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import type { ReactNode } from "react";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { languageStorageKey, useLocaleDocument } from "./locale";
import { Activity } from "../features/activity/Activity";
import { Settings } from "../features/settings/Settings";
import { LibraryWorkspace } from "../features/library/LibraryWorkspace";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../api/client", () => ({
  api: (path: string) => apiMock(path),
  apiBlob: () => Promise.resolve(null),
  apiDownload: vi.fn(),
  apiUpload: vi.fn(),
  bytes: () => "1,2 GB",
  platformName: (id: string | null) => id ?? "Onbekend",
}));

const now = "2026-10-22T10:00:00Z";
const library = { id: "lib-1", name: "Handhelds", path: "/mnt/games/handhelds", kind: "Mixed", isAvailable: true, isReadOnly: true, enabled: true, hashPolicy: "OnDemand", inspectArchives: true, maxConcurrency: 2, recursive: true, hasEntries: true, version: 1, lastVerifiedAt: now };
const scan = { id: "scan-1", libraryId: "lib-1", mode: "Deep", state: "Processing", stage: "Hashing", itemsCompleted: 420, itemsTotal: 1300, bytesCompleted: 1, bytesTotal: 2, error: null, createdAt: now, startedAt: now, finishedAt: null, newItems: 3, changedItems: 1, movedItems: 0, deletedItems: 0 };
const artifact = { id: "file-1", relativePath: "PC/Setup/game.exe", size: 1, mediaType: "application/x-msdownload", platform: "windows", confidence: "High", state: "Present", sha256: null, modifiedAt: now };

function serve(path: string): Promise<unknown> {
  if (path === "/scans") return Promise.resolve([scan]);
  if (path === "/libraries") return Promise.resolve([library]);
  if (path === "/libraries/health") return Promise.resolve([{ libraryId: "lib-1", artifacts: 10, games: 5, bytes: 1, detectedPlatforms: ["psvita"], lastFullScan: now, lastIncrementalScan: now }]);
  if (path === "/jobs") return Promise.resolve([{ id: "job-1", kind: "ArtworkEnrichment", state: "Leased", attempts: 1, maxAttempts: 3, itemsCompleted: 12, itemsTotal: 40, createdAt: now, updatedAt: now, error: null }]);
  if (path === "/system/status") return Promise.resolve({ hashedArtifacts: 1, presentArtifacts: 1, activeScans: 1, artifacts: 1, games: 1 });
  if (path === "/system/settings") return Promise.resolve({ defaultScanMode: "Quick" });
  if (path === "/system/capabilities") return Promise.resolve({ sourceMutation: false, executableLaunch: false, telemetry: false, formats: [{ id: "nes", level: "Verified", supported: true, version: "1" }] });
  if (path === "/collections") return Promise.resolve([]);
  if (path.startsWith("/artifacts?")) return Promise.resolve({ items: [artifact], page: 1, pageNumber: 1, pageSize: 50, total: 1 });
  return Promise.reject(new Error(`Unexpected request: ${path}`));
}

function Dutch({ children }: { children: ReactNode }) {
  useLocaleDocument();
  return <>{children}</>;
}

/** English that used to survive in the Dutch interface because it was split across text nodes. */
const knownEnglish = [
  "Hash policy", "archive inspection", "Archive inspection", "Find installers", "Platform / type", "Location",
  "No collections yet", "Create collection", "Follow this device", "Dark interface", "Light interface",
  "Source mutation", "Executable launch", "Technical progress", "Attempt", " of 1,300", "files checked", "Never scanned",
  "scan progress", "Verified ·", "Make dormant", "Verify safety",
];
function expectDutch() {
  const text = document.body.textContent ?? "";
  const labels = [...document.querySelectorAll("[aria-label],[placeholder],[aria-valuetext]")]
    .flatMap((element) => ["aria-label", "placeholder", "aria-valuetext"].map((name) => element.getAttribute(name) ?? ""))
    .join(" | ");
  for (const phrase of knownEnglish) {
    expect(text, `"${phrase}" is still English`).not.toContain(phrase);
    expect(labels, `"${phrase}" is still English in an attribute`).not.toContain(phrase);
  }
}

describe("Dutch interface", () => {
  beforeEach(() => {
    localStorage.setItem(languageStorageKey, "nl");
    apiMock.mockReset().mockImplementation(serve);
  });
  afterEach(() => {
    cleanup();
    localStorage.removeItem(languageStorageKey);
  });

  it("translates Activity, including assembled progress sentences, and the document title", async () => {
    render(<Dutch><Activity section="scans" /></Dutch>);
    await screen.findByText("420 van 1.300 · Hashen");
    expect(screen.getByRole("progressbar", { name: "Voortgang van scan Handhelds" })).toHaveAttribute("aria-valuetext", "420 van 1.300");
    expect(document.title).toBe("Ludarium — Inzicht in je gamearchief");
    expectDutch();
  });

  it("translates the Libraries settings", async () => {
    render(<Dutch><Settings section="libraries" /></Dutch>);
    await screen.findByText("Hashbeleid");
    expectDutch();
  });

  it("translates Advanced capabilities and Appearance", async () => {
    render(<Dutch><Settings section="advanced" /></Dutch>);
    await screen.findByText("Geverifieerd · versie 1");
    expectDutch();
    cleanup();
    render(<Dutch><Settings section="appearance" /></Dutch>);
    await screen.findByText("Dit apparaat volgen");
    expectDutch();
  });

  it("translates the Collections empty state and the Windows file table", async () => {
    render(<Dutch><LibraryWorkspace route={{ page: "Library", section: "collections" }} /></Dutch>);
    await screen.findByText("Nog geen collecties");
    expectDutch();
    cleanup();
    render(<Dutch><LibraryWorkspace route={{ page: "Library", section: "windows" }} /></Dutch>);
    await waitFor(() => expect(screen.getByText("Locatie")).toBeInTheDocument());
    expectDutch();
  });
});
