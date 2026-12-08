import assert from "node:assert/strict";
import { chromium } from "playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL;
const token = process.env.LUDARIUM_ADMIN_TOKEN;
const gameId = process.env.BROWSERPLAY_GAME_ID;
const evidencePath = process.env.BROWSERPLAY_EVIDENCE_PATH ?? "/evidence/live-browserplay.png";
const restoreEvidencePath = process.env.BROWSERPLAY_RESTORE_EVIDENCE_PATH ?? "/evidence/live-browserplay-restore.png";
assert.ok(baseUrl && token && gameId, "live browser-play gate environment is incomplete");

const apiHeaders = { Authorization: `Bearer ${token}` };
const capabilityResponse = await fetch(`${baseUrl}/api/v1/games/${gameId}/play-capability`, { headers: apiHeaders });
assert.equal(capabilityResponse.status, 200);
const capability = await capabilityResponse.json();
assert.equal(capability.available, true, JSON.stringify(capability));
assert.equal(capability.platform, "nes");
assert.equal(capability.core, "fceumm");
assert.equal(capability.automaticRestore, true);

const startSession = async () => {
  const response = await fetch(`${baseUrl}/api/v1/games/${gameId}/play-sessions`, {
    method: "POST",
    headers: apiHeaders
  });
  assert.equal(response.status, 201);
  const value = await response.json();
  assert.match(value.launchUrl, /^\/player\.html\?[^#]+#token=[a-f0-9]{64}$/);
  return value;
};
const cancelSession = session => fetch(`${baseUrl}/api/v1/play-sessions/${session.id}`, {
  method: "DELETE", headers: apiHeaders
});

const session = await startSession();

const launch = new URL(session.launchUrl, baseUrl);
const contentUrl = `${baseUrl}/api/v1/play-sessions/${session.id}/content`;
assert.equal((await fetch(contentUrl)).status, 404, "content must fail closed without the capability token");
const capabilityToken = new URLSearchParams(launch.hash.slice(1)).get("token");
const rangeResponse = await fetch(`${contentUrl}?token=${capabilityToken}`, { headers: { Range: "bytes=0-15" } });
assert.equal(rangeResponse.status, 206);
assert.equal(rangeResponse.headers.get("content-range"), "bytes 0-15/24592");
assert.deepEqual([...new Uint8Array(await rangeResponse.arrayBuffer())].slice(0, 4), [0x4e, 0x45, 0x53, 0x1a]);

const browser = await chromium.launch({ headless: true });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const consoleErrors = [];
const requestFailures = [];
page.on("console", message => { if (message.type() === "error") consoleErrors.push(message.text()); });
page.on("requestfailed", request => requestFailures.push(`${request.method()} ${request.url()}: ${request.failure()?.errorText}`));
try {
  await page.goto(launch.href, { waitUntil: "domcontentloaded" });
  await page.locator("#status").waitFor({ state: "detached", timeout: 60_000 });
  await page.locator("#game canvas").waitFor({ state: "visible", timeout: 30_000 });
  await page.waitForTimeout(2_000);
  await page.screenshot({ path: evidencePath, fullPage: true });
  await page.waitForFunction(() => typeof window.EJS_emulator?.gameManager?.getState === "function");
  const stateUpload = page.waitForResponse(response =>
    response.request().method() === "PUT" && response.url().includes(`/play-sessions/${session.id}/data/SaveState`));
  await page.evaluate(() => {
    const state = window.EJS_emulator.gameManager.getState();
    if (!(state instanceof Uint8Array) || state.byteLength === 0) throw new Error("EmulatorJS returned no savestate bytes");
    window.EJS_onSaveState({ state });
  });
  assert.equal((await stateUpload).status(), 200);
  assert.equal((await cancelSession(session)).status, 204);

  const restoredSession = await startSession();
  const restoredLaunch = new URL(restoredSession.launchUrl, baseUrl);
  const restoreDownload = page.waitForResponse(response =>
    response.request().method() === "GET" && response.url().includes(`/play-sessions/${restoredSession.id}/data/SaveState`));
  try {
    await page.goto(restoredLaunch.href, { waitUntil: "domcontentloaded" });
    assert.equal((await restoreDownload).status(), 200);
    await page.locator("#status").waitFor({ state: "detached", timeout: 60_000 });
    await page.locator("#game canvas").waitFor({ state: "visible", timeout: 30_000 });
    await page.waitForFunction(() => document.body.dataset.restoreComplete === "true" &&
      document.body.dataset.restoredState === "true");
    await page.screenshot({ path: restoreEvidencePath, fullPage: true });
  } finally {
    await cancelSession(restoredSession);
  }
  assert.equal(requestFailures.length, 0, requestFailures.join("\n"));
  assert.equal(consoleErrors.length, 0, consoleErrors.join("\n"));
} finally {
  await browser.close();
  await cancelSession(session);
}

console.log(`Live native browser-play and bound savestate restore passed: game=${gameId} core=fceumm ROM bytes=24592.`);
