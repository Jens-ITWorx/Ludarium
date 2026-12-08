import { chromium } from "playwright";
import AxeBuilder from "@axe-core/playwright";
const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:1230";
const token = process.env.LUDARIUM_ADMIN_TOKEN;
if (!token) throw new Error("LUDARIUM_ADMIN_TOKEN is required.");
const routes = ["Home", "Library", "Wishlist", "Attention", "Activity", "Settings"];
const viewports = [
  { name: "mobile-320", width: 320, height: 720 },
  { name: "mobile-360", width: 360, height: 800 },
  { name: "desktop", width: 1440, height: 900 },
  { name: "mobile", width: 390, height: 844 },
  { name: "mobile-430", width: 430, height: 932 },
  { name: "tablet-880", width: 880, height: 900 },
  { name: "desktop-1280", width: 1280, height: 800 },
  { name: "desktop-1920", width: 1920, height: 1080 },
  { name: "ultrawide-3440", width: 3440, height: 1440 },
];
const themes = ["dark", "light"];
const browser = await chromium.launch({ headless: true });
const failures = [];
const waitForApplication = async (page) => {
  try {
    await page.locator("main").waitFor({ state: "visible", timeout: 60_000 });
  } catch (error) {
    const snapshot = await page.locator("body").innerText().catch(() => "<body unavailable>");
    throw new Error(
      `Ludarium did not render its main landmark at ${page.url()}. Body: ${snapshot.slice(0, 500)}`,
      { cause: error },
    );
  }
};
const overflowNodes = (page) => page.evaluate(() => [...document.querySelectorAll("body *")]
  .filter((element) => {
    const rect = element.getBoundingClientRect();
    return rect.right > document.documentElement.clientWidth + 1 || rect.left < -1;
  })
  .slice(0, 12)
  .map((element) => {
    const rect = element.getBoundingClientRect();
    return `${element.tagName.toLowerCase()}.${[...element.classList].join(".")} [${Math.round(rect.left)},${Math.round(rect.right)}] ${(element.textContent ?? "").trim().slice(0, 36)}`;
  }));
try {
  for (const viewport of viewports) {
   for (const theme of themes) {
    const context = await browser.newContext({
      viewport,
      reducedMotion: "reduce",
      colorScheme: theme,
    });
    // The application stores an explicit preference, so the gate sets the same one a person would.
    await context.addInitScript((value) => localStorage.setItem("ludarium.theme", value), theme);
    const page = await context.newPage();
    await page.goto(`${baseUrl}/#Home`, { waitUntil: "networkidle" });
    await waitForApplication(page);
    const login = page.getByLabel("Administrator token");
    if (await login.isVisible()) {
      await login.fill(token);
      await page.getByRole("button", { name: "Open Ludarium" }).click();
      await login.waitFor({ state: "hidden" });
      await page.locator("main h1").waitFor({ state: "visible", timeout: 60_000 });
    }
    for (const route of routes) {
      await page.goto(`${baseUrl}/#${route}`, { waitUntil: "networkidle" });
      await page.waitForSelector("h1");
      if (await page.evaluate(() => document.documentElement.scrollWidth !== document.documentElement.clientWidth))
        failures.push({ viewport: viewport.name, theme, route, id: "horizontal-overflow", nodes: await overflowNodes(page) });
      const results = await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
        .analyze();
      for (const violation of results.violations)
        failures.push({
          viewport: viewport.name,
          theme,
          route,
          id: violation.id,
          impact: violation.impact,
          nodes: violation.nodes.map((n) => ({
            target: n.target,
            failure: n.failureSummary,
          })),
        });
    }
    await page.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
    await page.locator(".game-card").first().click();
    for (const violation of (
      await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
        .analyze()
    ).violations)
      failures.push({
        viewport: viewport.name,
        theme,
        route: "Game drawer",
        id: violation.id,
        nodes: violation.nodes.map((n) => n.target),
      });
    await page.getByRole("button", { name: "Close" }).click();
    await page.getByRole("button", { name: /search (?:games|ludarium)/i }).click();
    for (const violation of (
      await new AxeBuilder({ page })
        .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
        .analyze()
    ).violations)
      failures.push({
        viewport: viewport.name,
        theme,
        route: "Search dialog",
        id: violation.id,
        nodes: violation.nodes.map((n) => n.target),
      });
    // The theme actually applied must be the one asked for, or the run proves nothing.
    const applied = await page.evaluate(() => document.documentElement.dataset.theme);
    if (applied !== theme)
      failures.push({ viewport: viewport.name, theme, route: "theme", id: "theme-not-applied", nodes: [applied] });
    await context.close();
   }
  }
  // A 640 CSS-pixel viewport represents a 1280-pixel window at 200% browser zoom.
  const zoomContext = await browser.newContext({ viewport: { width: 640, height: 800 }, reducedMotion: "reduce" });
  const zoomPage = await zoomContext.newPage();
  await zoomPage.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
  await waitForApplication(zoomPage);
  const zoomLogin = zoomPage.getByLabel("Administrator token");
  if (await zoomLogin.isVisible()) {
    await zoomLogin.fill(token);
    await zoomPage.getByRole("button", { name: "Open Ludarium" }).click();
    await zoomLogin.waitFor({ state: "hidden" });
    await zoomPage.locator("main h1").waitFor({ state: "visible", timeout: 60_000 });
  }
  if (await zoomPage.evaluate(() => document.documentElement.scrollWidth !== document.documentElement.clientWidth))
    failures.push({ viewport: "desktop-200-percent-zoom", route: "Library", id: "horizontal-overflow", nodes: await overflowNodes(zoomPage) });
  await zoomContext.close();
} finally {
  await browser.close();
}
if (failures.length) {
  console.error(JSON.stringify(failures, null, 2));
  process.exitCode = 1;
} else
  console.log(
    `Accessibility gate passed: ${routes.length} routes and key overlays across ${viewports.length} viewports in ${themes.join(" and ")}.`,
  );
