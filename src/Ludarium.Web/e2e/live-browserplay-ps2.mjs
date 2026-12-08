import assert from "node:assert/strict";
import { chromium } from "playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL;
const token = process.env.LUDARIUM_ADMIN_TOKEN;
const gameId = process.env.BROWSERPLAY_GAME_ID;
const expectedBytes = Number(process.env.BROWSERPLAY_BYTES);
const startTimeout = Number(process.env.BROWSERPLAY_START_TIMEOUT || 120_000);
assert.ok(baseUrl && token && gameId && expectedBytes > 0, "PS2 gate environment is incomplete");

const apiHeaders = { Authorization: `Bearer ${token}` };
const capability = await (await fetch(`${baseUrl}/api/v1/games/${gameId}/play-capability`, { headers: apiHeaders })).json();
assert.equal(capability.available, true, JSON.stringify(capability));
assert.equal(capability.platform, "ps2");
assert.equal(capability.core, "playjs");
assert.equal(capability.emulator, "Ludarium Play!.js");
assert.equal(capability.automaticRestore, false);

const response = await fetch(`${baseUrl}/api/v1/games/${gameId}/play-sessions`, { method: "POST", headers: apiHeaders });
assert.equal(response.status, 201);
const session = await response.json();
assert.match(session.launchUrl, /^\/ps2-player\.html\?/);
const launch = new URL(session.launchUrl, baseUrl);
const capabilityToken = new URLSearchParams(launch.hash.slice(1)).get("token");
const contentUrl = `${baseUrl}/api/v1/play-sessions/${session.id}/content`;
assert.equal((await fetch(contentUrl)).status, 404);
const range = await fetch(`${contentUrl}?token=${capabilityToken}`, { headers: { Range: "bytes=0-15" } });
assert.equal(range.status, 206);
assert.equal(range.headers.get("content-range"), `bytes 0-15/${expectedBytes}`);

const browser = await chromium.launch({ headless: true });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const errors = [];
page.on("console", message => { if (message.type() === "error") errors.push(message.text()); });
page.on("pageerror", error => errors.push(error.message));
try {
  await page.goto(launch.href, { waitUntil: "domcontentloaded" });
  await page.waitForFunction(() => document.body.dataset.started === "true", null, { timeout: startTimeout });
  await page.locator("#outputCanvas").waitFor({ state: "visible" });
  const evidence = await page.evaluate(() => ({
    isolated: crossOriginIsolated,
    frames: Number(document.body.dataset.frames),
    size: window.LudariumPlay?.size,
    failed: Boolean(window.LudariumPlay?.disc?.failed),
    width: document.getElementById("outputCanvas")?.width,
    height: document.getElementById("outputCanvas")?.height
  }));
  assert.equal(evidence.isolated, true);
  assert.ok(evidence.frames > 0, JSON.stringify(evidence));
  assert.equal(evidence.size, expectedBytes);
  assert.equal(evidence.failed, false);
  assert.ok(evidence.width > 0 && evidence.height > 0);
  assert.deepEqual(errors, []);
  assert.equal((await fetch(`${baseUrl}/api/v1/play-sessions/${session.id}`, { method: "DELETE", headers: apiHeaders })).status, 204);
  console.log(`PS2 Play!.js gate passed ROM=${expectedBytes} frames=${evidence.frames} canvas=${evidence.width}x${evidence.height}.`);
} catch (error) {
  const diagnostics = await page.evaluate(() => ({
    status: document.getElementById("status")?.innerText,
    started: document.body.dataset.started,
    isolated: crossOriginIsolated,
    play: Boolean(window.LudariumPlay),
    frames: window.LudariumPlay?.module?.getFrames?.(),
    failed: String(window.LudariumPlay?.disc?.failed || ""),
    resources: performance.getEntriesByType("resource").map(entry => entry.name)
      .filter(name => /playjs|play-sessions/.test(name))
  })).catch(() => ({ page: "unavailable" }));
  throw new Error(`${error.message}\ndiagnostics=${JSON.stringify(diagnostics)}\nerrors=${errors.join("\n")}`, { cause: error });
} finally {
  await browser.close();
  await fetch(`${baseUrl}/api/v1/play-sessions/${session.id}`, { method: "DELETE", headers: apiHeaders });
}
