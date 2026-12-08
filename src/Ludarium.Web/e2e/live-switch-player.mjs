import assert from "node:assert/strict";
import { chromium } from "playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL;
const token = process.env.LUDARIUM_ADMIN_TOKEN;
const gameId = process.env.SWITCH_GAME_ID;
const evidencePath = process.env.SWITCH_EVIDENCE_PATH;
assert.ok(baseUrl && token && gameId, "Switch player gate environment is incomplete");

const authorization = { Authorization: `Bearer ${token}` };
const browser = await chromium.launch({ headless: true });
const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
const page = await context.newPage();
const errors = [];
const failures = [];
let sockets = 0;
let session;

page.on("console", message => { if (message.type() === "error") errors.push(message.text()); });
page.on("pageerror", error => errors.push(error.message));
page.on("requestfailed", request => failures.push(`${request.method()} ${request.url()}: ${request.failure()?.errorText}`));
page.on("websocket", () => { sockets += 1; });

try {
  const created = await context.request.post(`${baseUrl}/api/v1/games/${gameId}/switch-player-sessions`, {
    headers: authorization
  });
  assert.equal(created.status(), 201, await created.text());
  session = await created.json();

  const navigation = await page.goto(session.launchUrl, { waitUntil: "domcontentloaded", timeout: 60_000 });
  assert.equal(navigation?.status(), 200);
  await page.locator("video, canvas").first().waitFor({ state: "attached", timeout: 60_000 });
  await page.waitForTimeout(5_000);

  const surface = await page.evaluate(() => ({
    title: document.title,
    videos: document.querySelectorAll("video").length,
    canvases: document.querySelectorAll("canvas").length,
    passwordFields: document.querySelectorAll('input[type="password"]').length,
    text: document.body.innerText.slice(0, 1_000)
  }));
  assert.ok(surface.videos + surface.canvases > 0, JSON.stringify(surface));
  assert.equal(surface.passwordFields, 0, "Embedded player exposed a login form");
  assert.ok(!/sign in|log in|login/i.test(surface.text), "Embedded player exposed a login prompt");
  assert.ok(sockets > 0, "Selkies signalling WebSocket did not connect");
  assert.deepEqual(errors, []);
  assert.deepEqual(failures, []);
  if (process.env.SWITCH_REFRESH_GAME_LIST === "1") {
    // Eden's refresh control is rendered inside the streamed desktop rather than the browser DOM.
    // The validation viewport is fixed above, so this targets the lower-left refresh icon.
    await page.mouse.click(229, 574);
    await page.waitForTimeout(30_000);
  }
  if (evidencePath) await page.screenshot({ path: evidencePath, fullPage: true });

  for (const action of ["pause-resume", "pause-resume", "fullscreen", "stop"]) {
    const controlled = await context.request.post(`${baseUrl}/api/v1/switch-player-sessions/${session.id}/actions`, {
      headers: authorization,
      data: { action }
    });
    assert.equal(controlled.status(), 202, `${action}: ${await controlled.text()}`);
  }

  const ended = await context.request.delete(`${baseUrl}/api/v1/switch-player-sessions/${session.id}`, {
    headers: authorization
  });
  assert.equal(ended.status(), 204);
  session = undefined;
  assert.equal((await page.reload({ waitUntil: "domcontentloaded" }))?.status(), 401);
  console.log(`Embedded Switch gate passed media=${surface.videos + surface.canvases} websockets=${sockets}; revoked session returned 401.`);
} catch (error) {
  const diagnostics = await page.evaluate(() => ({
    title: document.title,
    text: document.body.innerText.slice(0, 1_000),
    videos: document.querySelectorAll("video").length,
    canvases: document.querySelectorAll("canvas").length
  })).catch(() => ({ page: "unavailable" }));
  throw new Error(`${error.message}\ndiagnostics=${JSON.stringify(diagnostics)}\nerrors=${errors.join("\n")}\nfailures=${failures.join("\n")}`, { cause: error });
} finally {
  if (session) {
    await context.request.delete(`${baseUrl}/api/v1/switch-player-sessions/${session.id}`, {
      headers: authorization
    }).catch(() => undefined);
  }
  await browser.close();
}
