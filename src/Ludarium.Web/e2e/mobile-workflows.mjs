import assert from "node:assert/strict";
import { chromium, devices, webkit } from "playwright";

// Run against Vite and e2e/mock-visual-audit-api.mjs. The test only changes synthetic data.
const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:5173";
const token = process.env.LUDARIUM_ADMIN_TOKEN ?? "visual-audit";
const fixture = await fetch(new URL("/api/v1/system/status", baseUrl), { headers: { Authorization: `Bearer ${token}` } });
assert.equal((await fixture.json()).version, "visual-audit", "The mobile workflow suite requires the visual-audit fixture");

async function assertFits(page, view) {
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  assert.ok(overflow <= 1, `${view} extends ${overflow}px beyond the viewport`);
}

async function openMore(page, destination) {
  await page.getByRole("button", { name: "More", exact: true }).tap();
  await page.getByRole("dialog").getByRole("link", { name: new RegExp(destination) }).tap();
  await page.getByRole("heading", { name: destination, exact: true }).waitFor();
}

async function searchAndOpenGame(page) {
  const open = page.getByRole("button", { name: "Search Ludarium" });
  await open.tap();
  const search = page.getByRole("dialog", { name: "Search Ludarium" });
  await search.getByRole("button", { name: "Close search" }).tap();
  await search.waitFor({ state: "hidden" });
  await page.waitForFunction(() => document.activeElement?.matches(".mobile-search-action"));
  await open.tap();

  // Refuse the initial search request, then let its retry reach the fixture normally.
  await page.route(/\/api\/v1\/artifacts\?.*/, (route) => route.fulfill({ status: 503, json: { detail: "The fixture is restarting." } }), { times: 1 });
  await search.getByRole("combobox").fill("Lumines");
  await search.getByText("Search is temporarily unavailable", { exact: false }).waitFor();
  await search.getByRole("button", { name: "Try again" }).tap();
  const match = search.getByRole("option", { name: /Lumines/ });
  await match.waitFor();
  assert.equal(await search.getByRole("option").count(), 1);
  await assertFits(page, "Search results");
  await match.tap();
  const detail = page.getByRole("dialog", { name: "Lumines" });
  await detail.getByRole("region", { name: "Play options" }).waitFor();
  await assertFits(page, "Game details");
  await detail.getByRole("button", { name: "Close", exact: true }).tap();
  await detail.waitFor({ state: "hidden" });
}

async function filterAndRecover(page) {
  await page.locator(".mobile-nav").getByRole("link", { name: "Library" }).tap();
  const card = page.getByRole("button", { name: "View details for Lumines" });
  await card.waitFor();
  await page.getByRole("button", { name: /Filters.*view/i }).tap();
  await page.getByRole("button", { name: "Favourites", exact: true }).tap();
  await page.getByRole("heading", { name: "No games match these filters" }).waitFor();
  await page.getByRole("button", { name: "Clear filters", exact: true }).tap();
  await card.waitFor();
  assert.equal(await page.locator(".game-card").count(), 8);
  await assertFits(page, "Library after clearing filters");
}

async function recoverPlayer(page) {
  const gameId = "00000000-0000-0000-0000-000000000003";
  const emulator = "Fixture player";
  const sessionId = "mobile-workflow-session";
  const launchUrl = new URL("/fixture-player.html", baseUrl).href;
  const capability = { gameId, available: true, state: "Available", platform: "snes", emulator, core: "snes9x" };
  await page.route(`**/games/${gameId}/play-capability`, (route) => route.fulfill({ json: capability }));
  await page.route(`**/games/${gameId}/play-sessions`, (route) => {
    assert.equal(route.request().method(), "POST");
    return route.fulfill({ json: { ...capability, id: sessionId, state: "Ready", launchUrl } });
  });
  await page.route(`**/play-sessions/${sessionId}`, (route) => {
    assert.equal(route.request().method(), "DELETE");
    return route.fulfill({ status: 204 });
  });
  let loads = 0;
  await page.route(launchUrl, (route) => {
    const state = ++loads === 1 ? "error" : "ready";
    return route.fulfill({ contentType: "text/html", body: `<!doctype html><title>Fixture player</title>
      <script>addEventListener("message", (event) => {
        if (event.origin === location.origin && event.data?.type === "ludarium:player-status") {
          document.documentElement.dataset.asked = "yes";
          if ("${state}" === "ready") parent.postMessage({ type: "ludarium:player-state", state: "ready" }, location.origin);
        }
      });</script>` });
  });
  await page.getByRole("button", { name: "View details for Lumines" }).tap();
  const detail = page.getByRole("dialog", { name: "Lumines" });
  await detail.getByRole("button", { name: "Play now" }).tap();
  const player = page.getByRole("region", { name: "Browser player for Lumines" });
  const frame = player.frameLocator("iframe");
  await frame.locator("html[data-asked=yes]").waitFor({ state: "attached" });
  await player.getByText(`Starting ${emulator}…`, { exact: true }).waitFor();
  assert.equal(await player.getByText("Player ready", { exact: true }).count(), 0, "Opening the frame alone must not qualify the player");
  await frame.locator("html").evaluate(() => parent.postMessage({ type: "ludarium:player-state", state: "error" }, location.origin));
  await player.getByText("The browser player did not start.").waitFor();
  await player.getByRole("button", { name: "Try again" }).tap();
  await player.getByText("Player ready", { exact: true }).waitFor({ state: "attached" });
  assert.equal(loads, 2);
  const portrait = page.viewportSize();
  await page.setViewportSize({ width: portrait.height, height: portrait.width });
  await page.waitForFunction(() => matchMedia("(orientation: landscape)").matches);
  const bounds = await player.locator("iframe").evaluate((frame) => {
    const box = frame.getBoundingClientRect();
    return { top: box.top, bottom: box.bottom, height: box.height, viewport: innerHeight };
  });
  assert.ok(bounds.top >= -1 && bounds.bottom <= bounds.viewport + 1 && bounds.height > 100, `Landscape frame clipped: ${JSON.stringify(bounds)}`);
  await assertFits(page, "Landscape player");
  await page.setViewportSize(portrait);
  await Promise.all([
    page.waitForResponse((response) => response.ok() && response.url().endsWith(`/play-sessions/${sessionId}`)),
    player.getByRole("button", { name: "Exit game" }).tap(),
  ]);
  await player.waitFor({ state: "hidden" });
  await detail.getByRole("button", { name: "Close", exact: true }).tap();
}

async function inspectActivity(page) {
  const roots = ["Handhelds", "Stored library", "Empty library"].map((name, index) => ({
    id: `fixture-root-${index}`, name, path: `/library/fixture-${index}`, kind: "Rom",
    enabled: index !== 1, hasEntries: index !== 2, isAvailable: true, isReadOnly: true,
    hashPolicy: "OnDemand", inspectArchives: false, maxConcurrency: 1, recursive: true,
    version: 1, lastVerifiedAt: null,
  }));
  await page.route("**/api/v1/libraries", (route) => route.fulfill({ json: roots }));
  await page.route("**/api/v1/libraries/health", (route) => route.fulfill({ json: roots.map((root, index) => ({
    libraryId: root.id, artifacts: index === 2 ? 0 : 6, games: 0, bytes: index === 2 ? 0 : 16384,
    detectedPlatforms: [], lastFullScan: null, lastIncrementalScan: null, lastIntegrityScan: null,
    hashedArtifacts: index === 2 ? 0 : 4, unhashedBytes: index === 2 ? 0 : 2048,
  })) }));
  const writes = [];
  const recordWrite = (request) => { if (request.method() === "POST") writes.push(request.url()); };
  page.on("request", recordWrite);
  await openMore(page, "Activity");
  await page.getByRole("combobox", { name: "Scan type" }).selectOption("Integrity");
  assert.equal(await page.getByRole("combobox", { name: "Scan type" }).inputValue(), "Integrity");
  const coverage = page.locator("section.scan-freshness");
  const active = coverage.locator("article").filter({ hasText: "Handhelds" });
  const dormant = coverage.locator("article").filter({ hasText: "Stored library" });
  await active.getByText("4 of 6 present files have a recorded SHA-256.").waitFor();
  await active.getByText(/2 files \(.+\) without SHA-256/).waitFor();
  assert.equal(await active.getByRole("link", { name: "Manage hash backlog" }).getAttribute("href"), "#Settings?view=scanning");
  await dormant.getByText("Dormant", { exact: true }).waitFor();
  assert.equal(await dormant.getByRole("link").count(), 0);
  await coverage.getByText("No present files indexed").waitFor();
  await page.getByRole("button", { name: "Account and preferences" }).tap();
  const account = page.locator("#account-panel");
  await account.getByRole("button", { name: "Nederlands" }).tap();
  await active.getByText("Voor 4 van 6 aanwezige bestanden is een SHA-256 vastgelegd.").waitFor();
  await active.getByRole("link", { name: "Hashwachtrij beheren" }).waitFor();
  await dormant.getByText("Slapend", { exact: true }).waitFor();
  await account.getByRole("button", { name: "English" }).tap();
  await page.getByRole("button", { name: "Account and preferences" }).tap();
  await page.getByRole("navigation", { name: "Activity views" }).getByRole("link", { name: "History" }).tap();
  await page.getByRole("heading", { name: "Scan history" }).waitFor();
  await assertFits(page, "Scan history");
  page.off("request", recordWrite);
  assert.deepEqual(writes, [], "Inspecting scan coverage must not submit a command");
}

async function reviewAndUndo(page) {
  await openMore(page, "Attention");
  await page.getByRole("button", { name: /Incomplete related file group/ }).tap();
  const detail = page.getByRole("dialog");
  await detail.getByText("PS Vita/Review/companion.bin").waitFor();
  await detail.getByRole("button", { name: "Resolve group" }).tap();
  const confirm = page.getByRole("alertdialog", { name: "Resolve this group?" });
  await confirm.getByRole("textbox").fill("Checked the synthetic companion file");
  const [submitted] = await Promise.all([
    page.waitForRequest((request) => request.method() === "POST" && new URL(request.url()).pathname.endsWith("/review-groups/resolve")),
    confirm.getByRole("button", { name: "Resolve group" }).tap(),
  ]);
  const { ids, expectedCount, resolution } = submitted.postDataJSON();
  assert.equal(ids.length, expectedCount);
  assert.equal(resolution, "Checked the synthetic companion file");
  const undo = page.locator(".undo");
  await Promise.all([
    page.waitForResponse((response) => response.ok() && response.url().endsWith("/undo")),
    undo.getByRole("button", { name: "Undo" }).tap(),
  ]);
  await undo.waitFor({ state: "hidden" });
  await assertFits(page, "Review queue");
}

for (const [engine, device] of [[chromium, "Pixel 7"], [webkit, "iPhone 13"]]) {
  // WebKit's Linux headless port can suppress animation frames even on a visible document.
  // A virtual X display gives its native touch-action stability checks a real rendering clock.
  const useDisplay = engine === webkit && process.platform === "linux" && Boolean(process.env.DISPLAY);
  const browser = await engine.launch({ headless: !useDisplay });
  try {
    const context = await browser.newContext({ ...devices[device], locale: "en-US", reducedMotion: "reduce" });
    await context.addInitScript(() => {
      localStorage.setItem("ludarium.language", "en");
    });
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", (error) => errors.push(error.message));
    await page.goto(baseUrl);
    await page.evaluate(() => {
      document.addEventListener("touchstart", (event) => {
        if (event.isTrusted && event.touches.length) document.documentElement.dataset.touchVerified = "yes";
      }, { once: true });
    });
    const credential = page.getByLabel("Administrator token", { exact: true });
    await credential.tap();
    await credential.fill(token);
    await page.getByRole("button", { name: "Open Ludarium" }).tap();
    await credential.waitFor({ state: "hidden" });
    assert.equal(await page.locator("html").getAttribute("data-touch-verified"), "yes", "Login must receive a native touch event");
    await searchAndOpenGame(page);
    await filterAndRecover(page);
    await recoverPlayer(page);
    await inspectActivity(page);
    await reviewAndUndo(page);
    assert.deepEqual(errors, [], device);
    console.log(`${engine.name()} · ${device}: touch search, retry, details, filters, player recovery, activity and review undo passed.`);
  } finally {
    await browser.close();
  }
}
