import assert from "node:assert/strict";
import { mkdir } from "node:fs/promises";
import { chromium } from "playwright";
const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:1230";
const token = process.env.LUDARIUM_ADMIN_TOKEN;
if (!token) throw new Error("LUDARIUM_ADMIN_TOKEN is required.");
const screenshotDir = process.env.PLAYWRIGHT_SCREENSHOT_DIR;
const mutateCatalog = process.env.PLAYWRIGHT_MUTATE_CATALOG !== "0";
const browser = await chromium.launch({ headless: true });
const errors = [];
const homeHeading = (page) => page.locator(".home-status h1, .home-play h1");
async function authenticate(page) {
  page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
  page.on("pageerror", (e) => errors.push(e.message));
  await page.goto(`${baseUrl}/#Home`, { waitUntil: "networkidle" });
  await page.locator("main").waitFor({ state: "visible", timeout: 60_000 });
  const login = page.getByLabel("Administrator token");
  if (await login.isVisible()) {
    await login.fill(token);
    await page.getByRole("button", { name: "Open Ludarium" }).click();
    await login.waitFor({ state: "hidden" });
  }
  await homeHeading(page).waitFor();
}
async function api(path) {
  const response = await fetch(`${baseUrl}/api/v1${path}`, {
    headers: { Authorization: `Bearer ${token}` },
  });
  // One run spends about 550 reads of the API's 1200-per-minute budget, and the browser's own
  // requests share that budget, so a third run inside the same minute is refused. That is the
  // limiter working, not a defect: give it a minute.
  if (response.status === 429)
    throw new Error(`GET ${path} was rate limited. Wait a minute between runs against one host.`);
  if (!response.ok) throw new Error(`GET ${path} responded ${response.status}.`);
  return response.json();
}
/**
 * Finds a game the archive cannot play.
 *
 * The play panel's refusal is only a real assertion when the game genuinely has no playable copy.
 * Naming a title here tied the gate to one operator's archive, so it asks the catalogue instead.
 */
/** A refusal has to say what was wrong; an empty 400 tells a client nothing. */
async function assertRefusalsCarryAMessage() {
  const response = await fetch(`${baseUrl}/api/v1/libraries`, {
    method: "POST",
    headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
    body: JSON.stringify({ name: "gate", path: "/library/games", kind: "Rom", hashPolicy: "NotAPolicy" }),
  });
  assert.equal(response.status, 400);
  const body = await response.json();
  // The API answers every refusal as RFC 7807 problem details: `title` names the kind, `detail` says why.
  assert.ok(body.title && body.detail, "a request the API could not read was refused without saying why");
}
async function findUnplayableGame() {
  const catalog = await api("/games?pageSize=50");
  const games = catalog.items ?? catalog;
  assert.ok(games.length > 0, "The candidate archive holds no games to open.");
  const capabilities = await api(
    `/games/play-capabilities?ids=${games.map((game) => game.id).join(",")}`,
  );
  const blocked = new Set(capabilities.filter((entry) => !entry.available).map((entry) => entry.gameId));
  const game = games.find((candidate) => blocked.has(candidate.id));
  assert.ok(game, "Every game in the candidate archive is playable; this step needs one that is not.");
  return game;
}
async function shot(page, name) {
  if (!screenshotDir) return;
  await mkdir(screenshotDir, { recursive: true });
  await page.screenshot({
    path: `${screenshotDir}/${name}.png`,
    fullPage: true,
  });
}
try {
  const desktop = await browser.newContext({
    viewport: { width: 1440, height: 900 },
    reducedMotion: "reduce",
  });
  const page = await desktop.newPage();
  await authenticate(page);
  await page.evaluate(() => {
    const buttons = Array.from({ length: 17 }, () => ({ pressed: false, touched: false, value: 0 }));
    const pad = { axes: [0, 0, 0, 0], buttons, connected: true, id: "Ludarium workflow gamepad", index: 0, mapping: "standard", timestamp: 1, vibrationActuator: null };
    Object.defineProperty(navigator, "getGamepads", { configurable: true, value: () => [pad] });
    Object.defineProperty(window, "__ludariumWorkflowPad", { configurable: true, value: pad });
    const event = new Event("gamepadconnected");
    Object.defineProperty(event, "gamepad", { value: pad });
    dispatchEvent(event);
  });
  await page.locator(".controller-status").waitFor();
  assert.ok(await page.getByText("Controller ready").isVisible());
  await page.evaluate(() => { window.__ludariumWorkflowPad.buttons[13] = { pressed: true, touched: true, value: 1 }; });
  await page.waitForFunction(() => Boolean(document.activeElement?.closest("main .page")), undefined, { timeout: 2_000 });
  await page.evaluate(() => { window.__ludariumWorkflowPad.buttons[13] = { pressed: false, touched: false, value: 0 }; });
  assert.equal(await page.evaluate(() => Boolean(document.activeElement?.closest("main .page"))), true);
  await page.evaluate(() => { window.__ludariumWorkflowPad.buttons[9] = { pressed: true, touched: true, value: 1 }; });
  await page.getByRole("dialog", { name: "Search Ludarium" }).waitFor();
  await page.evaluate(() => { window.__ludariumWorkflowPad.buttons[9] = { pressed: false, touched: false, value: 0 }; });
  await page.waitForTimeout(40);
  await page.evaluate(() => { window.__ludariumWorkflowPad.buttons[1] = { pressed: true, touched: true, value: 1 }; });
  await page.getByRole("dialog", { name: "Search Ludarium" }).waitFor({ state: "hidden" });
  await page.evaluate(() => {
    Object.defineProperty(navigator, "getGamepads", { configurable: true, value: () => [] });
    const event = new Event("gamepaddisconnected");
    Object.defineProperty(event, "gamepad", { value: window.__ludariumWorkflowPad });
    dispatchEvent(event);
  });
  await page.locator(".controller-status").waitFor({ state: "detached" });
  await page.waitForLoadState("networkidle");
  assert.doesNotMatch(await page.locator(".home-status :is(h1, h2)").first().innerText(), /\b1 items\b/i);
  // The primary sidebar stays focused on the eight top-level destinations. Deep archive and
  // playability tools remain available inside Library and Settings instead of duplicating routes.
  assert.equal(await page.locator("aside nav a").count(), 8);
  for (const name of ["Collections", "Platforms"])
    assert.ok(await page.locator(".app-shell > aside").getByRole("link", { name }).isVisible(), `${name} is missing`);
  // A configured archive offers a scan or a review; an empty one names the step that comes first.
  assert.ok(
    await page
      .getByRole("button", { name: /scan libraries|review priorities/i })
      .or(page.getByRole("link", { name: /view active scan|add a library/i }))
      .first()
      .isVisible(),
  );
  assert.equal(await page.locator(".metric").count(), 4);
  // Keep the archive summary compact. The cover shelf, platform shelf and wishlist each
  // have a separate budget because they add a row without changing the archive summary.
  const homeHasRecent = await page.locator(".home-play h1, .home-recent h2").count() > 0;
  const homeBudget = homeHasRecent ? 1700 : 1380;
  const heroHeight = await page.locator(".home-status").evaluate((section) => section.getBoundingClientRect().height);
  const metricHeight = await page.locator(".metric-grid").evaluate((section) => section.getBoundingClientRect().height);
  assert.ok(heroHeight <= 440, `Home hero is ${heroHeight}px tall; its budget is 440px.`);
  assert.ok(metricHeight <= 140, `Home metrics are ${metricHeight}px tall; their budget is 140px.`);
  let shelfHeight = 0;
  for (const [label, budget] of [["Recently added", 320], ["Platforms", 260], ["Your wishlist", 300]]) {
    const shelf = page.getByRole("region", { name: label, exact: true });
    const height = await shelf.evaluateAll((sections) =>
      sections.reduce((total, section) => total + section.getBoundingClientRect().height, 0));
    assert.ok(height <= budget, `${label} is ${Math.ceil(height)}px tall; its budget is ${budget}px.`);
    shelfHeight += height;
  }
  const homeHeight = await page.evaluate(() => document.documentElement.scrollHeight);
  const homeSummaryHeight = Math.ceil(homeHeight - shelfHeight);
  assert.ok(homeSummaryHeight <= homeBudget, `Home excluding shelves is ${homeSummaryHeight}px tall; its budget is ${homeBudget}px.`);
  if (homeHasRecent)
    assert.ok(
      (await page.locator(".home-play .home-recent-list, .home-recent .home-recent-list").evaluateAll((lists) =>
        lists.reduce((height, list) => height + list.getBoundingClientRect().height, 0))) <= 320,
      "the recently-played section grew past the two rows its own limit allows",
    );
  await shot(page, "home-desktop");
  await assertRefusalsCarryAMessage();
  const unplayable = await findUnplayableGame();
  await page.getByRole("button", { name: /search games/i }).click();
  await page.getByLabel("Search games, files, paths or hashes").fill(unplayable.title);
  const option = page.getByRole("option").filter({ hasText: unplayable.title }).first();
  await option.waitFor();
  await option.click();
  await page.waitForURL((url) => url.hash.startsWith("#Library?") &&
    new URLSearchParams(url.hash.split("?")[1]).get("id") === unplayable.id);
  await page.getByRole("dialog", { name: unplayable.title, exact: true }).waitFor();
  const detailHeading = page.locator(".detail-lead h3");
  assert.equal(await detailHeading.innerText(), unplayable.title);
  for (const theme of ["light", "dark"]) {
    await page.emulateMedia({ colorScheme: theme });
    await page.locator(`html[data-theme="${theme}"]`).waitFor({ state: "attached" });
    const contrast = await detailHeading.evaluate((heading) => {
      const luminance = (color) => {
        const channels = color.match(/[\d.]+/g).slice(0, 3).map((value) => {
          const channel = Number(value) / 255;
          return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
        });
        return channels[0] * 0.2126 + channels[1] * 0.7152 + channels[2] * 0.0722;
      };
      const text = luminance(getComputedStyle(heading).color);
      const surface = luminance(getComputedStyle(heading.closest(".detail-lead")).backgroundColor);
      return (Math.max(text, surface) + 0.05) / (Math.min(text, surface) + 0.05);
    });
    assert.ok(contrast >= 4.5, `The game title has ${contrast.toFixed(2)}:1 contrast in the ${theme} theme.`);
  }
  await page.emulateMedia({ colorScheme: "light" });
  await shot(page, "game-detail-desktop");
  const playOptions = page.getByRole("region", { name: "Play options" });
  const refusal = playOptions.getByRole("link", { name: "Why can’t this start?" });
  await refusal.waitFor();
  assert.match(await refusal.getAttribute("href"), /#Settings\?view=repair$/);
  assert.equal(await playOptions.getByRole("button", { name: /^Play (now|in .+)$/ }).count(), 0);
  assert.ok((await playOptions.locator(".play-panel-copy strong").innerText()).trim(), "The refusal must name a reason.");
  if (mutateCatalog) {
    const metadataValue = `Ludarium synthetic fixture studio ${Date.now()}`;
    await page.getByRole("button", { name: "Edit metadata" }).click();
    await page.getByLabel("Developer").fill(metadataValue);
    await page.getByRole("button", { name: "Save changes" }).click();
    await page.getByText(/manual field saved and locked/i).waitFor();
    await page.getByText("More details", { exact: true }).click();
    await page.getByRole("tab", { name: "Provenance" }).click();
    assert.ok(await page.getByText(/manually locked/i).first().isVisible());
    await page.getByRole("tab", { name: "Overview" }).click();
    assert.ok(await page.getByText(metadataValue).isVisible());
  }
  await page.getByRole("button", { name: "Close" }).click();
  await page.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
  assert.ok(
    await page
      .getByRole("link", { name: "Games", exact: true })
      .getAttribute("class")
      .then((x) => x?.includes("active")),
  );
  const platformRailLink = page.locator('.library-platform-rail a[href*="platform="]').first();
  await platformRailLink.waitFor();
  await platformRailLink.click();
  assert.match(page.url(), /platform=/);
  await page.getByLabel("Active filters").waitFor();
  await page.waitForFunction(() => {
    const select = [...document.querySelectorAll("label.field")]
      .find((label) => label.textContent?.includes("Platform"))
      ?.querySelector("select");
    return select instanceof HTMLSelectElement && select.value !== "all";
  });
  assert.notEqual(
    await page.locator("label.field").filter({ hasText: "Platform" }).locator("select").inputValue(),
    "all",
  );
  await page.getByRole("button", { name: "Reset filters" }).click();
  if (mutateCatalog) {
    const browserPlay = page.getByRole("button", { name: /play .+ in browser/i }).first();
    await browserPlay.waitFor();
    const playLabel = await browserPlay.getAttribute("aria-label");
    const playedTitle = playLabel?.replace(/^Play /, "").replace(/ in browser$/, "");
    assert.ok(playedTitle, "A browser-playable title is required for the recently-played gate.");
    await browserPlay.click();
    const player = page.getByRole("region", { name: new RegExp(`Browser player for ${playedTitle.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}`) });
    await player.waitFor();
    await player.getByRole("button", { name: "Exit game" }).click();
    await player.waitFor({ state: "hidden" });
    await page.getByRole("button", { name: "Close" }).click();
    await page.goto(`${baseUrl}/#Home`, { waitUntil: "networkidle" });
    const recentSection = page.getByRole("region", { name: "Jump back in" });
    await recentSection.waitFor();
    const recent = recentSection.getByRole("article").filter({ hasText: playedTitle }).first();
    await recent.getByRole("link", { name: `Open details for ${playedTitle}` }).waitFor();
    const recentPlay = recent.getByRole("button", { name: /^(Play|Resume)$/ });
    await recentPlay.waitFor();
    await recentPlay.click();
    const resumedPlayer = page.getByRole("region", { name: new RegExp(`Browser player for ${playedTitle.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}`) });
    await resumedPlayer.waitFor();
    await resumedPlayer.getByRole("button", { name: "Exit game" }).click();
    await resumedPlayer.waitFor({ state: "hidden" });
    await page.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
  }
  // Any platform the archive actually holds proves the filter; naming one tied the gate to an
  // archive that happened to contain Windows installers.
  const [firstPlatform] = await api("/platforms");
  assert.ok(firstPlatform, "The candidate archive reports no platforms to filter on.");
  await page
    .locator("label.field")
    .filter({ hasText: "Platform" })
    .locator("select")
    .selectOption(firstPlatform.platform);
  await page.waitForLoadState("networkidle");
  assert.match(page.url(), /platform=/);
  await page.locator(".game-card").first().waitFor();
  assert.ok((await page.locator(".game-card").count()) > 0);
  assert.equal(
    await page.locator(".collection-toolbar").evaluate((toolbar) =>
      [...toolbar.children].every((child) => {
        const item = child.getBoundingClientRect();
        const bounds = toolbar.getBoundingClientRect();
        return item.left >= bounds.left - 1 && item.right <= bounds.right + 1;
      }),
    ),
    true,
  );
  // A grid that gave a column to only the first few controls squeezed the rest to a sliver: the
  // operator read "Any s" where the option says "Any status", and a quick filter was cut off.
  assert.deepEqual(
    await page.locator(".collection-toolbar select").evaluateAll((controls) =>
      controls.filter((control) => control.getBoundingClientRect().width < 120)
        .map((control) => control.closest("label")?.textContent ?? "unnamed"),
    ),
    [],
  );
  assert.equal(await page.getByLabel("Active filters").count(), 1);
  await page.getByRole("button", { name: "Compact" }).click();
  assert.ok((await page.locator(".game-browser.density-compact").count()) === 1);
  await page.reload({ waitUntil: "networkidle" });
  assert.ok((await page.locator(".game-browser.density-compact").count()) === 1);
  await page.getByRole("button", { name: "Reset filters" }).click();
  assert.equal(await page.getByLabel("Active filters").count(), 0);
  if (mutateCatalog) {
    // Organising more than one game at a time is a per-game write behind one control, so the proof
    // that it worked has to come from the games themselves rather than from the message on screen.
    const catalog = await api("/games?pageSize=50");
    const [first, second] = catalog.items ?? catalog;
    assert.ok(second, "Bulk organising needs at least two games in the archive.");
    await page.getByText("Library actions", { exact: true }).click();
    await page.getByRole("button", { name: "Select games", exact: true }).click();
    for (const game of [first, second])
      await page.getByRole("checkbox", { name: `Select ${game.title}` }).check();
    const bulk = page.getByRole("group", { name: "2 selected games" });
    await bulk.waitFor();
    await bulk.getByRole("button", { name: "Favourite", exact: true }).click();
    await page.getByText(/Favourite applied to 2 games/).waitFor();
    for (const game of [first, second])
      assert.equal((await api(`/games/${game.id}/state`)).favorite, true, `${game.title} was not favourited`);

    // A completed change clears the selection, so tagging starts from a fresh one.
    const tag = `Gate ${Date.now()}`;
    for (const game of [first, second])
      await page.getByRole("checkbox", { name: `Select ${game.title}` }).check();
    await bulk.waitFor();
    await bulk.getByLabel("Add tag").fill(tag);
    await bulk.getByRole("button", { name: "Add", exact: true }).click();
    await page.getByText(new RegExp(`Tag ${tag} applied to 2 games`)).waitFor();
    for (const game of [first, second]) {
      const applied = (await api(`/games/${game.id}/tags`)).find((entry) => entry.name === tag);
      assert.ok(applied, `${game.title} did not receive the tag`);
      const removed = await fetch(`${baseUrl}/api/v1/games/${game.id}/tags/${applied.id}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` },
      });
      assert.ok(removed.ok, `the gate could not remove its own tag from ${game.title}`);
    }

    // Undo what the gate changed, so a rerun starts from the archive it found.
    for (const game of [first, second])
      await page.getByRole("checkbox", { name: `Select ${game.title}` }).check();
    await bulk.waitFor();
    await bulk.getByRole("button", { name: "Unfavourite" }).click();
    await page.getByText(/Remove favourite applied to 2 games/).waitFor();
    for (const game of [first, second])
      assert.equal((await api(`/games/${game.id}/state`)).favorite, false, `${game.title} stayed favourited`);
  }
  await shot(page, "library-desktop");
  await page.locator(".app-shell > aside").getByRole("link", { name: "Platforms", exact: true }).click();
  await page.getByText("Your platforms").waitFor();
  await page.locator(".platform-grid > a").first().click();
  await page.getByLabel("Active filters").waitFor();
  await page.getByRole("link", { name: "Windows installers" }).click();
  await page.getByRole("heading", { name: "Library" }).waitFor();
  await page.getByRole("link", { name: /Files/ }).click();
  await page.getByText("Advanced file view").waitFor();
  const file = page.locator(".file-list > button").first();
  await file.focus();
  await file.press("Enter");
  await page.getByText("Technical details").waitFor();
  await page.getByText("Technical details").click();
  assert.ok(await page.getByText("Content identity").isVisible());
  await page.getByRole("button", { name: "Close" }).click();
  await page.goto(`${baseUrl}/#Wishlist`, { waitUntil: "networkidle" });
  await page.getByRole("heading", { name: "Wishlist", level: 1, exact: true }).waitFor();
  const wishTitle = `Synthetic wishlist ${Date.now()}`;
  await page.getByRole("button", { name: "Add a game" }).click();
  await page.getByLabel("Game title").fill(wishTitle);
  await page.getByLabel("Priority").last().selectOption("High");
  await page.getByLabel("Status").last().selectOption("WaitingForSale");
  await page.getByLabel("Target price").fill("30");
  await page.getByRole("spinbutton", { name: "Current price" }).fill("20");
  await page.getByLabel("Note").fill("Release workflow fixture");
  await page.getByRole("button", { name: "Add to wishlist" }).click();
  await page.getByText(wishTitle).waitFor();
  await page.getByText(/target reached/).waitFor();
  await page.goto(`${baseUrl}/#Home`, { waitUntil: "networkidle" });
  await page.getByRole("heading", { name: "Your wishlist" }).waitFor();
  await page.getByText(wishTitle).waitFor();
  await page.goto(`${baseUrl}/#Wishlist`, { waitUntil: "networkidle" });
  await page.getByLabel("Search wishlist").fill(wishTitle);
  // Every assertion stays inside this run's own card, so an entry left behind by an interrupted
  // run cannot satisfy or confuse it.
  const wishCard = page.locator(".wishlist-card", { hasText: wishTitle });
  await wishCard.getByText(wishTitle).click();
  await page.getByLabel("Note").fill("Updated release workflow fixture");
  await page.getByLabel("Status").last().selectOption("Reserved");
  await page.getByRole("spinbutton", { name: "Current price" }).fill("35");
  await page.getByRole("button", { name: "Save changes" }).click();
  await wishCard.locator(".wishlist-note", { hasText: "Updated release workflow fixture" }).waitFor();
  await wishCard.locator(".wishlist-card-status", { hasText: "Reserved" }).waitFor();
  await wishCard.getByText(wishTitle).click();
  await page.getByRole("button", { name: "Remove" }).click();
  // Removal asks in the application's own focus-trapped dialog, not the browser's, and its button
  // names the action rather than saying "OK".
  const removeWish = page.getByRole("alertdialog");
  await removeWish.waitFor();
  assert.match(await removeWish.getByRole("heading").innerText(), new RegExp(wishTitle));
  await removeWish.getByRole("button", { name: "Remove from wishlist" }).click();
  await removeWish.waitFor({ state: "detached" });
  await wishCard.waitFor({ state: "detached" });
  await shot(page, "wishlist-desktop");
  await page.goto(`${baseUrl}/#Attention`, { waitUntil: "networkidle" });
  await page.getByRole("heading", { name: "Attention", exact: true }).waitFor();
  await shot(page, "attention-desktop");
  const item = page.locator(".attention-list > button").first();
  if (await item.count()) {
    await item.click();
    await page.getByText("Recommended action").waitFor();
    const defer = page.getByRole("button", { name: "Defer" });
    if (await defer.count()) {
      const classify = page.getByRole("button", { name: "Classify as support content" });
      if (await classify.count()) await classify.click();
      else await defer.click();
      await page.getByRole("button", { name: "Undo" }).waitFor();
      await page.getByRole("button", { name: "Undo" }).click();
    }
  }
  await page.goto(`${baseUrl}/#Activity`, { waitUntil: "networkidle" });
  await page.getByText("Scan all libraries").waitFor();
  assert.equal(await page.getByLabel("Scan type").locator("option").count(), 3);
  await page.getByRole("link", { name: "Snapshots" }).click();
  await page.getByText("Integrity snapshots").waitFor();
  await page.getByRole("link", { name: "History", exact: true }).click();
  await page.getByRole("heading", { name: "Scan history" }).waitFor();
  await page.getByRole("link", { name: "Exports", exact: true }).click();
  await page.getByRole("button", { name: /Inventory JSON/ }).click();
  const inventoryStatus = page.getByRole("status").filter({ hasText: "Inventory JSON" });
  await inventoryStatus.waitFor({ timeout: 90_000 });
  assert.doesNotMatch(await inventoryStatus.innerText(), /undefined/);
  await page.getByRole("button", { name: /Integrity manifest/ }).click();
  await page.getByRole("status").filter({ hasText: "Integrity manifest" }).waitFor({ timeout: 90_000 });
  await shot(page, "activity-desktop");
  await page.goto(`${baseUrl}/#Settings`, { waitUntil: "networkidle" });
  await page.getByText("Game libraries").waitFor();
  await page.locator(".library-settings article").first().waitFor();
  // Settings must show every configured archive, not merely three of them.
  const libraries = await api("/libraries");
  assert.equal(await page.locator(".library-settings article").count(), libraries.length);
  await page.getByRole("button", { name: "Add library" }).click();
  await page.getByRole("heading", { name: "Add a game library" }).waitFor();
  await page.getByRole("button", { name: "Cancel" }).click();
  await shot(page, "settings-desktop");
  // Follow the focused Settings destination for playability. It opens on the games that need
  // attention, and when none do it must say so rather than reading as a dead end.
  await page.getByRole("navigation", { name: "Settings sections" })
    .getByRole("link", { name: "Playability & naming", exact: true }).click();
  await page.getByRole("heading", { name: "Playability & repair" }).waitFor();
  const blocked = Number(
    (await page.locator(".repair-summary article").filter({ hasText: "Needs attention" })
      .locator("b").innerText()).replace(/\D/g, ""),
  );
  if (blocked === 0) {
    assert.equal(await page.getByText("No games match these filters").count(), 0);
    assert.ok(await page.getByText("Every checked game can start").isVisible());
  }
  await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
  await page.locator(".app-shell > aside").getByRole("link", { name: "Home", exact: true }).click();
  await homeHeading(page).waitFor();
  assert.equal(await page.evaluate(() => window.scrollY), 0);
  assert.equal(errors.length, 0, `Console errors: ${errors.join("; ")}`);
  assert.equal(
    await page.evaluate(
      () =>
        document.documentElement.scrollWidth ===
        document.documentElement.clientWidth,
    ),
    true,
  );
  await desktop.close();
  const mobile = await browser.newContext({
    viewport: { width: 390, height: 844 },
    reducedMotion: "reduce",
  });
  const mp = await mobile.newPage();
  await authenticate(mp);
  assert.equal(await mp.locator(".mobile-nav a").count(), 3);
  assert.equal(await mp.locator(".mobile-nav > a, .mobile-nav > button").count(), 5);
  for (const destination of ["Home", "Library", "Search Ludarium", "Wishlist", "More"]) {
    assert.ok(await mp.locator(".mobile-nav").getByRole(destination === "Search Ludarium" || destination === "More" ? "button" : "link", { name: destination }).isVisible());
  }
  assert.equal(
    await mp.locator(".app-shell > aside").evaluate((e) => getComputedStyle(e).display),
    "none",
  );
  await shot(mp, "home-mobile");
  await mp.locator(".mobile-nav").getByRole("link", { name: "Library" }).click();
  await mp.getByRole("heading", { name: "Library" }).waitFor();
  assert.equal(
    await mp.getByRole("navigation", { name: "Library views" }).evaluate(
      (tabs) => tabs.scrollWidth <= tabs.clientWidth,
    ),
    true,
  );
  await mp.getByRole("button", { name: "Filters & view" }).click();
  const mobilePlatform = mp.locator("label.field").filter({ hasText: "Platform" }).locator("select");
  await mobilePlatform.locator("option").nth(1).waitFor({ state: "attached" });
  await mobilePlatform.selectOption({ index: 1 });
  await mp.waitForLoadState("networkidle");
  assert.match(mp.url(), /platform=/);
  await mp.locator(".game-card").first().click();
  assert.equal(
    await mp
      .locator(".drawer")
      .evaluate((e) => Math.round(e.getBoundingClientRect().width)),
    390,
  );
  await shot(mp, "game-detail-mobile");
  await mp.getByRole("button", { name: "Close" }).click();
  await mp.locator(".drawer").waitFor({ state: "hidden" });
  await mp.locator(".mobile-nav").getByRole("button", { name: "More" }).click();
  await mp.getByRole("dialog", { name: "More in Ludarium" }).getByRole("link", { name: /Attention/ }).click();
  await mp.getByRole("heading", { name: "Attention", exact: true }).waitFor();
  assert.match(mp.url(), /view=decisions/);
  await mp.getByRole("button", { name: "Filters", exact: true }).click();
  assert.equal(await mp.getByLabel("Filter attention items").count(), 1);
  await mp.getByPlaceholder("Cause, path or action").fill("unlikely-filter-value");
  await mp.getByText("No matching items").waitFor();
  await shot(mp, "attention-mobile");
  await mp.locator(".mobile-nav").getByRole("button", { name: "More" }).click();
  await mp.getByRole("dialog", { name: "More in Ludarium" }).getByRole("link", { name: /Settings/ }).click();
  await mp.getByRole("heading", { name: "Settings" }).waitFor();
  const mobileSettingsSelect = mp.getByLabel("Settings section", { exact: true });
  await mobileSettingsSelect.waitFor({ state: "visible" });
  assert.ok(await mobileSettingsSelect.isVisible());
  assert.equal(await mobileSettingsSelect.locator('option[value="repair"]').count(), 1);
  await mobileSettingsSelect.selectOption("repair");
  await mp.getByRole("heading", { name: "Playability & repair" }).waitFor();
  assert.equal(
    await mp.getByRole("navigation", { name: "Settings sections" }).isVisible(),
    false,
  );
  assert.equal(
    await mp.evaluate(
      () =>
        document.documentElement.scrollWidth ===
        document.documentElement.clientWidth,
    ),
    true,
  );
  await mobile.close();
  console.log(
    "UX workflow gate passed: Home, global search, Library, Wishlist CRUD, Attention, Activity, Settings and mobile flows.",
  );
} finally {
  await browser.close();
}
