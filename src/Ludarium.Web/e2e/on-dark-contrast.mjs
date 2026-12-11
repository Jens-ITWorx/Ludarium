import { chromium } from "playwright";

/**
 * Painted contrast for the primary archive surfaces in both themes.
 *
 * axe cannot judge all text drawn over a gradient, a film or an image.
 * This gate measures what is actually painted. It hides each text element, captures the pixels that
 * were behind it, and compares the text colour against the closest-luminance background pixel, so a
 * single bright patch behind a label cannot be averaged away.
 *
 * Usage: PLAYWRIGHT_BASE_URL=http://127.0.0.1:5173 LUDARIUM_ADMIN_TOKEN=… node e2e/on-dark-contrast.mjs
 * Run it against the visual-audit mock API (e2e/mock-visual-audit-api.mjs). One check resolves a
 * review group to reach the undo bar; it runs only when the server identifies itself as that mock,
 * so pointing the gate at a real archive never changes it.
 */
const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:1230";
const token = process.env.LUDARIUM_ADMIN_TOKEN ?? "visual-audit";
const minimum = 4.5;
const checks = [
  { route: "#Home", selectors: [".home-status :is(h1,h2)", ".home-status-copy > p:not(.eyebrow)", ".home-status-summary b", ".home-status-summary span", ".home-status :is(button,a).primary", "header .avatar"] },
  { route: "#Library?view=games&id=00000000-0000-0000-0000-000000000001", selectors: [".detail-lead h3", ".detail-lead h3 + p", ".play-panel-kicker", ".play-panel-copy strong", ".play-panel-copy small", ".archive-proof-strip small", ".archive-proof-strip b", ".detail-lead .artwork-source"] },
  { route: "#Wishlist", selectors: [".wishlist-card-status", ".wishlist-card-copy small", ".wishlist-hero small", ".wishlist-card-copy em"] },
  { route: "#Attention", selectors: [".app-shell aside nav a > i", ".attention-count", ".page-heading h1", ".page-heading p", ".attention-workbench-summary small", ".attention-workbench-summary p"] },
  { route: "#Attention", setup: "resolve", selectors: [".undo span", ".undo button"] },
  { route: "#Activity", selectors: [".page-heading h1", ".scan-launch h2", ".scan-launch p"] },
];

const parse = (value) => (value.match(/[\d.]+/g) ?? []).map(Number);
const luminance = ([r, g, b]) => {
  const channel = (value) => {
    const c = value / 255;
    return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
};
const ratio = (a, b) => {
  const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
};

const browser = await chromium.launch({ headless: true });
const failures = [];
const results = [];
try {
  for (const theme of ["light", "dark"]) {
    const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, reducedMotion: "reduce", colorScheme: theme });
    await context.addInitScript(([value, preference]) => {
      try {
        sessionStorage.setItem("ludarium.adminToken", value);
        localStorage.setItem("ludarium.theme", preference);
        localStorage.setItem("ludarium.language", "en");
      } catch { /* about:blank has no storage */ }
    }, [token, theme]);
    const page = await context.newPage();
    for (const { route, selectors, setup } of checks) {
      await page.goto(`${baseUrl}/${route}`, { waitUntil: "networkidle" });
      await page.locator("main").waitFor({ state: "visible" });
      if (setup === "resolve") {
        const version = await page.evaluate(async (value) => (await fetch("/api/v1/system/status", { headers: { Authorization: `Bearer ${value}` } }).then((response) => response.json()).catch(() => ({}))).version, token);
        if (version !== "visual-audit") {
          results.push(`skip   ${route} undo bar: only measured against the visual-audit mock`);
          continue;
        }
        // The undo bar only exists after an action, so the gate performs one against the mock.
        await page.getByRole("button", { name: /Incomplete related file group/ }).click();
        await page.getByRole("button", { name: "Resolve group" }).click();
        await page.getByRole("alertdialog").getByRole("button", { name: "Resolve group" }).click();
        await page.locator(".undo").waitFor();
      }
      for (const selector of selectors) {
        const element = page.locator(selector).first();
        try {
          await element.waitFor({ state: "visible", timeout: 10_000 });
        } catch {
          failures.push(`${theme} ${route} ${selector}: not rendered`);
          continue;
        }
        await element.scrollIntoViewIfNeeded();
        const color = parse(await element.evaluate((node) => {
          const style = getComputedStyle(node);
          return style.webkitTextFillColor || style.color;
        }));
        // Measure behind the glyphs themselves, not the element's box: a round control or a padded
        // pill would otherwise sample the page around it.
        const box = await element.evaluate((node) => {
          const range = document.createRange();
          range.selectNodeContents(node);
          const rect = range.getBoundingClientRect();
          return { x: rect.left, y: rect.top, width: rect.width, height: rect.height };
        });
        if (!box || box.width < 1 || box.height < 1) {
          failures.push(`${theme} ${route} ${selector}: has no measurable text`);
          continue;
        }
        await element.evaluate((node) => {
          // Decorations (status dots, icons, glows) are not the text being judged.
          const probe = document.createElement("style");
          probe.id = "contrast-probe";
          probe.textContent = `
            [data-contrast-probe], [data-contrast-probe] * {
              color: transparent !important; -webkit-text-fill-color: transparent !important; text-shadow: none !important;
            }
            [data-contrast-probe]::before, [data-contrast-probe]::after, [data-contrast-probe] :is(i, svg) {
              visibility: hidden !important;
            }`;
          document.head.append(probe);
          node.dataset.contrastProbe = "";
        });
        const shot = await page.screenshot({ clip: box, animations: "disabled" });
        await element.evaluate((node) => {
          document.getElementById("contrast-probe")?.remove();
          delete node.dataset.contrastProbe;
        });
        const pixels = await page.evaluate(async (data) => {
          const image = new Image();
          image.src = `data:image/png;base64,${data}`;
          await image.decode();
          const canvas = document.createElement("canvas");
          canvas.width = image.width;
          canvas.height = image.height;
          const context2d = canvas.getContext("2d");
          context2d.drawImage(image, 0, 0);
          const raw = context2d.getImageData(0, 0, image.width, image.height).data;
          const sample = [];
          const step = Math.max(1, Math.floor(raw.length / 4 / 600));
          for (let index = 0; index < raw.length; index += 4 * step) sample.push([raw[index], raw[index + 1], raw[index + 2]]);
          return sample;
        }, shot.toString("base64"));
        const worst = Math.min(...pixels.map((pixel) => ratio(color.slice(0, 3), pixel)));
        results.push(`${theme.padEnd(5)} ${worst.toFixed(2).padStart(6)}  ${route.split("?")[0]} ${selector}`);
        if (worst < minimum) failures.push(`${theme} ${route} ${selector}: ${worst.toFixed(2)}:1 is below ${minimum}:1`);
      }
    }
    await context.close();
  }
} finally {
  await browser.close();
}
console.log(results.join("\n"));
if (failures.length) {
  console.error(`\n${failures.length} contrast failure(s):\n${failures.join("\n")}`);
  process.exitCode = 1;
} else {
  console.log("\nAll measured text clears 4.5:1 against the pixels painted behind it.");
}
