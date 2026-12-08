import assert from "node:assert/strict";
import { chromium, request } from "playwright";
import AxeBuilder from "@axe-core/playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL ?? "http://127.0.0.1:1230";
const token = process.env.LUDARIUM_ADMIN_TOKEN;
if (!token) throw new Error("LUDARIUM_ADMIN_TOKEN is required.");

const errors = [];
const browser = await chromium.launch({ headless: true });
const api = await request.newContext({
  baseURL: `${baseUrl}/api/v1/`,
  extraHTTPHeaders: { Authorization: `Bearer ${token}` },
});

try {
  const title = `Vault browser fixture ${Date.now()}`;
  const created = await api.post("games", { data: { title } });
  assert.equal(created.status(), 201, await created.text());
  const game = await created.json();

  const context = await browser.newContext({
    viewport: { width: 1440, height: 900 },
    reducedMotion: "reduce",
  });
  const page = await context.newPage();
  page.on("console", (message) => message.type() === "error" && errors.push(message.text()));
  page.on("pageerror", (error) => errors.push(error.message));
  await page.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
  const login = page.getByLabel("Administrator token");
  await page.waitForFunction(() =>
    document.querySelector('.game-browser, .empty-state') !== null ||
    document.body.innerText.includes('Administrator token'));
  if (await login.isVisible()) {
    await login.fill(token);
    await page.getByRole("button", { name: "Open Ludarium" }).click();
    await login.waitFor({ state: "hidden" });
    await page.goto(`${baseUrl}/#Library`, { waitUntil: "networkidle" });
  }

  await page.getByLabel("Search games").fill(title);
  const card = page.locator(".game-card", { hasText: title });
  await card.waitFor();
  await card.click();
  await page.locator(".drawer").waitFor();
  await page.getByRole("tab", { name: "Saves & states" }).click();

  const vault = page.locator(".detail-section", {
    has: page.getByRole("heading", { name: "Game Data Vault" }),
  });
  await vault.getByLabel("Name").fill("Main campaign");
  await vault.getByLabel("Emulator or core").fill("mGBA");
  await vault.getByLabel("Device").fill("Steam Deck");
  await vault.getByLabel("Notes").fill("Browser release fixture");
  const firstPayload = Buffer.from("SYNTHETIC-SAVE|browser|progress=42");
  await vault.getByLabel(/Save or state file/).setInputFiles({
    name: "browser-slot.sav",
    mimeType: "application/octet-stream",
    buffer: firstPayload,
  });
  await vault.getByRole("button", { name: "Add to vault" }).click();
  await vault.getByText(/stored as revision 1/i).waitFor();

  const vaultCard = vault.locator(".vault-card", { hasText: "Main campaign" });
  await vaultCard.getByText("browser-slot.sav").waitFor();
  assert.match((await vaultCard.locator(".vault-evidence code").textContent()) ?? "", /^[a-f0-9]{12}…$/);

  const firstDownloadPromise = page.waitForEvent("download");
  await vaultCard.getByRole("button", { name: "Download current" }).click();
  const firstDownload = await firstDownloadPromise;
  assert.equal(firstDownload.suggestedFilename(), "browser-slot.sav");
  const firstStream = await firstDownload.createReadStream();
  const firstChunks = [];
  for await (const chunk of firstStream) firstChunks.push(chunk);
  assert.deepEqual(Buffer.concat(firstChunks), firstPayload);

  const secondPayload = Buffer.from("SYNTHETIC-SAVE|browser|progress=99");
  await vaultCard.locator('input[type="file"]').setInputFiles({
    name: "browser-slot.sav",
    mimeType: "application/octet-stream",
    buffer: secondPayload,
  });
  await vaultCard.getByText(/Revision 2 stored/i).waitFor();
  await vaultCard.getByText("2 revisions · immutable history").click();
  await vaultCard.getByText("Revision 2", { exact: true }).waitFor();
  assert.equal(await vaultCard.locator(".vault-revision").count(), 2);

  await vaultCard.getByRole("button", { name: "Edit details" }).click();
  await vaultCard.getByLabel("Device").fill("Living room handheld");
  await vaultCard.getByRole("button", { name: "Save details" }).click();
  await vaultCard.getByText(/metadata updated/i).waitFor();
  const desktopA11y = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
    .analyze();
  assert.equal(desktopA11y.violations.length, 0, JSON.stringify(desktopA11y.violations));

  await page.setViewportSize({ width: 390, height: 844 });
  assert.equal(
    await page.locator(".drawer").evaluate((element) => Math.round(element.getBoundingClientRect().width)),
    390,
  );
  assert.equal(
    await page.evaluate(() => document.documentElement.scrollWidth === document.documentElement.clientWidth),
    true,
  );
  const mobileA11y = await new AxeBuilder({ page })
    .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"])
    .analyze();
  assert.equal(mobileA11y.violations.length, 0, JSON.stringify(mobileA11y.violations));

  await vaultCard.getByRole("button", { name: "Delete" }).click();
  // Deleting an entry asks in the application's own dialog, whose button names the action.
  const removeEntry = page.getByRole("alertdialog");
  await removeEntry.waitFor();
  await removeEntry.getByRole("button", { name: "Delete vault entry" }).click();
  await removeEntry.waitFor({ state: "detached" });
  await vaultCard.waitFor({ state: "detached" });
  await vault.getByText("The vault is empty").waitFor();
  const summary = await api.get(`games/${game.id}/data/summary`);
  assert.equal(summary.status(), 200, await summary.text());
  assert.deepEqual(await summary.json(), { saves: 0, saveStates: 0, revisions: 0, bytes: 0 });
  assert.equal(errors.length, 0, `Console errors: ${errors.join("; ")}`);
  await context.close();
  console.log("Game Data Vault browser gate passed: create, evidence, download, revision, history, edit, mobile reflow and delete.");
} finally {
  await api.dispose();
  await browser.close();
}
