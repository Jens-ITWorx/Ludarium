import { mkdir } from "node:fs/promises";
import { resolve } from "node:path";
import { chromium } from "playwright";
import AxeBuilder from "@axe-core/playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:4173";
const output = resolve(process.cwd(), "../../artifacts/visual-audit");
await mkdir(output, { recursive: true });

const platforms = [
  { platform: "switch", games: 73, artifacts: 2240, bytes: 824_000_000_000 },
  { platform: "nds", games: 67, artifacts: 980, bytes: 33_000_000_000 },
  { platform: "windows", games: 41, artifacts: 3210, bytes: 1_170_000_000_000 },
  { platform: "ps5", games: 28, artifacts: 1370, bytes: 993_800_000_000 },
  { platform: "psx", games: 21, artifacts: 420, bytes: 19_000_000_000 },
  { platform: "n64", games: 18, artifacts: 210, bytes: 760_000_000 },
  { platform: "snes", games: 16, artifacts: 190, bytes: 490_000_000 },
  { platform: "gba", games: 15, artifacts: 170, bytes: 330_000_000 },
  { platform: "psvita", games: 14, artifacts: 540, bytes: 58_000_000_000 },
  { platform: "gamecube", games: 13, artifacts: 380, bytes: 24_000_000_000 },
];

const status = {
  version: "visual-review",
  schemaVersion: 27,
  libraries: 3,
  artifacts: 13_856,
  presentArtifacts: 13_856,
  games: 347,
  releases: 351,
  bundles: 0,
  totalBytes: 3_670_000_000_000,
  hashedArtifacts: 0,
  recognizedArtifacts: 13_500,
  unknownArtifacts: 356,
  missingArtifacts: 0,
  duplicateArtifacts: 0,
  duplicateBytes: 0,
  openReviews: 0,
  criticalFindings: 0,
  activeScans: 0,
  rootsRequiringAttention: 0,
  excludedSupportGames: 0,
  unresolvedGameCandidates: 0,
  lastFullScanAt: "2026-08-12T08:30:00Z",
  lastIncrementalScanAt: "2026-08-12T08:30:00Z",
  catalogImportedWithoutScan: false,
  confidencePercent: 98.6,
};

function payloadFor(pathname) {
  if (pathname.endsWith("/system/status")) return status;
  if (pathname.endsWith("/platforms")) return platforms;
  if (pathname.endsWith("/system/storage")) return { libraries: [
    { name: "Games", bytes: 2_676_200_000_000 },
    { name: "PS4 Games", bytes: 0 },
    { name: "PS5 Games", bytes: 993_800_000_000 },
  ] };
  if (pathname.endsWith("/wishlist/summary")) return { total: 0, upcoming: 0 };
  if (pathname.includes("/wishlist")) return { items: [], total: 0, page: 1, pageSize: 3 };
  return [];
}

const browser = await chromium.launch({ headless: true });
try {
  for (const viewport of [
    { name: "wide", width: 1920, height: 1080, captureFull: false },
    { name: "desktop", width: 1440, height: 1000, captureFull: true },
    { name: "tablet", width: 768, height: 900, captureFull: false },
    { name: "mobile", width: 390, height: 844, captureFull: true },
    { name: "mobile-320", width: 320, height: 720, captureFull: false },
  ]) {
    const context = await browser.newContext({ viewport, reducedMotion: "reduce", colorScheme: "dark" });
    await context.addInitScript(() => {
      sessionStorage.setItem("ludarium.adminToken", "visual-review-token");
      localStorage.setItem("ludarium.language", "nl");
      localStorage.setItem("ludarium.theme", "dark");
    });
    const page = await context.newPage();
    const consoleErrors = [];
    page.on("console", (message) => { if (message.type() === "error") consoleErrors.push(message.text()); });
    await page.route("**/api/v1/**", async (route) => {
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(payloadFor(new URL(route.request().url()).pathname)) });
    });
    await page.goto(`${baseUrl}/#Home`, { waitUntil: "networkidle" });
    const atlas = page.locator(".archive-atlas");
    await atlas.waitFor({ state: "visible" });

    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    if (overflow > 1) throw new Error(`${viewport.name}: document overflows by ${overflow}px`);
    const tiles = atlas.locator(".archive-atlas-map li:visible");
    const expectedTiles = 5; // Four independently browsable platforms, plus their combined remainder.
    if (await tiles.count() !== expectedTiles) throw new Error(`${viewport.name}: expected ${expectedTiles} visible atlas regions, found ${await tiles.count()}`);
    for (const platform of ["windows", "ps5", "switch", "psvita"]) {
      if (await tiles.locator(`a[href="#Library?view=games&platform=${platform}"]`).count() !== 1)
        throw new Error(`${viewport.name}: missing shelf link for ${platform}`);
    }

    const grouped = tiles.locator('a[href="#Library?view=platforms"]');
    await grouped.focus();
    const ledger = atlas.locator(".archive-atlas-ledger");
    if (await ledger.locator("dd").nth(1).innerText() !== "150" || await ledger.locator('a[href="#Library?view=platforms"]').count() !== 1)
      throw new Error(`${viewport.name}: grouped region must retain all 150 games and link to the platform overview`);

    await tiles.nth(1).locator("a").focus();
    const selectedLabel = await tiles.nth(1).locator(".archive-atlas-tile-copy b").innerText();
    if (await atlas.locator(".archive-atlas-ledger h3").innerText() !== selectedLabel) throw new Error(`${viewport.name}: keyboard focus did not update the archive ledger`);

    const axe = await new AxeBuilder({ page }).include(".home-atlas-section").withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    if (axe.violations.length) throw new Error(`${viewport.name}: accessibility violations: ${axe.violations.map((item) => item.id).join(", ")}`);
    if (consoleErrors.length) throw new Error(`${viewport.name}: console errors: ${consoleErrors.join(" | ")}`);

    await page.locator(".home-atlas-section").screenshot({ path: resolve(output, `archive-atlas-${viewport.name}.png`) });
    if (viewport.captureFull) {
      await page.evaluate(() => window.scrollTo({ top: 0, left: 0, behavior: "auto" }));
      await page.screenshot({ path: resolve(output, `archive-atlas-home-${viewport.name}.png`), fullPage: true });
    }
    await context.close();
  }
  console.log(`Archive Atlas visual, overflow, keyboard and accessibility checks passed. Screenshots: ${output}`);
} finally {
  await browser.close();
}
