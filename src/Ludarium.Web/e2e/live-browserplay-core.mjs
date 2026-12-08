import assert from "node:assert/strict";
import { chromium } from "playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL;
const token = process.env.LUDARIUM_ADMIN_TOKEN;
const gameId = process.env.BROWSERPLAY_GAME_ID;
const expectedPlatform = process.env.BROWSERPLAY_PLATFORM;
const expectedCore = process.env.BROWSERPLAY_CORE;
const expectedBytes = Number(process.env.BROWSERPLAY_BYTES);
const expectedMagic = (process.env.BROWSERPLAY_MAGIC ?? "").split(",").filter(Boolean).map(value => Number.parseInt(value, 16));
const evidencePath = process.env.BROWSERPLAY_EVIDENCE_PATH;
const restoreEvidencePath = process.env.BROWSERPLAY_RESTORE_EVIDENCE_PATH;
const startTimeout = Number(process.env.BROWSERPLAY_START_TIMEOUT ?? 90_000);
assert.ok(baseUrl && token && gameId && expectedPlatform && expectedCore && expectedBytes > 0,
  "core gate environment is incomplete");

const apiHeaders = { Authorization: `Bearer ${token}` };
const capability = await (await fetch(`${baseUrl}/api/v1/games/${gameId}/play-capability`, { headers: apiHeaders })).json();
assert.equal(capability.available, true, JSON.stringify(capability));
assert.equal(capability.platform, expectedPlatform);
assert.equal(capability.core, expectedCore);
assert.equal(capability.automaticRestore, true);

const startSession = async () => {
  const response = await fetch(`${baseUrl}/api/v1/games/${gameId}/play-sessions`, { method: "POST", headers: apiHeaders });
  assert.equal(response.status, 201);
  return response.json();
};
const cancelSession = session => fetch(`${baseUrl}/api/v1/play-sessions/${session.id}`, { method: "DELETE", headers: apiHeaders });
const session = await startSession();
const launch = new URL(session.launchUrl, baseUrl);
const capabilityToken = new URLSearchParams(launch.hash.slice(1)).get("token");
const contentUrl = `${baseUrl}/api/v1/play-sessions/${session.id}/content`;
assert.equal((await fetch(contentUrl)).status, 404);
const range = await fetch(`${contentUrl}?token=${capabilityToken}`, { headers: { Range: "bytes=0-15" } });
assert.equal(range.status, 206);
assert.equal(range.headers.get("content-range"), `bytes 0-15/${expectedBytes}`);
assert.deepEqual([...new Uint8Array(await range.arrayBuffer())].slice(0, expectedMagic.length), expectedMagic);

const browser = await chromium.launch({ headless: true });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const consoleErrors = [];
const requestFailures = [];
const externalRequests = [];
const expectedOrigin = new URL(baseUrl).origin;
page.on("console", message => {
  if (message.type() !== "error") return;
  const location = message.location().url;
  if (location.endsWith("/favicon.ico")) return;
  consoleErrors.push(`${location || "console"}: ${message.text()}`);
});
page.on("requestfailed", request => requestFailures.push(`${request.method()} ${request.url()}: ${request.failure()?.errorText}`));
page.on("request", request => {
  const url = new URL(request.url());
  if ((url.protocol === "http:" || url.protocol === "https:") && url.origin !== expectedOrigin)
    externalRequests.push(`${request.method()} ${request.url()}`);
});
try {
  await page.goto(launch.href, { waitUntil: "domcontentloaded" });
  await page.locator("#status").waitFor({ state: "detached", timeout: startTimeout });
  await page.locator("#game canvas").waitFor({ state: "visible", timeout: 60_000 });
  await page.waitForFunction(() => typeof window.EJS_emulator?.gameManager?.getState === "function", null, { timeout: 60_000 });
  await page.waitForTimeout(2_000);
  const stateUpload = page.waitForResponse(response => response.request().method() === "PUT" &&
    response.url().includes(`/play-sessions/${session.id}/data/SaveState`), { timeout: 60_000 });
  const stateBytes = await page.evaluate(() => {
    const state = window.EJS_emulator.gameManager.getState();
    if (!(state instanceof Uint8Array) || state.byteLength === 0) throw new Error("core returned no savestate bytes");
    window.EJS_onSaveState({ state });
    return state.byteLength;
  });
  assert.ok(stateBytes > 0);
  assert.equal((await stateUpload).status(), 200);
  if (evidencePath) await page.screenshot({ path: evidencePath, fullPage: true });
  assert.equal((await cancelSession(session)).status, 204);

  const restoredSession = await startSession();
  const restoredLaunch = new URL(restoredSession.launchUrl, baseUrl);
  const restoreDownload = page.waitForResponse(response => response.request().method() === "GET" &&
    response.url().includes(`/play-sessions/${restoredSession.id}/data/SaveState`), { timeout: 60_000 });
  try {
    await page.goto(restoredLaunch.href, { waitUntil: "domcontentloaded" });
    assert.equal((await restoreDownload).status(), 200);
    await page.locator("#status").waitFor({ state: "detached", timeout: 90_000 });
    await page.locator("#game canvas").waitFor({ state: "visible", timeout: 60_000 });
    await page.waitForFunction(() => document.body.dataset.restoreComplete === "true" &&
      document.body.dataset.restoredState === "true", null, { timeout: 60_000 });
    if (restoreEvidencePath) await page.screenshot({ path: restoreEvidencePath, fullPage: true });
  } finally {
    await cancelSession(restoredSession);
  }
  assert.equal(externalRequests.length, 0, `player made external requests:\n${externalRequests.join("\n")}`);
  assert.equal(requestFailures.length, 0, requestFailures.join("\n"));
  assert.equal(consoleErrors.length, 0, consoleErrors.join("\n"));
  console.log(`Core restore gate passed platform=${expectedPlatform} core=${expectedCore} ROM=${expectedBytes} state=${stateBytes}.`);
} catch (error) {
  const statusText = await page.locator("#status").textContent().catch(() => "status element unavailable");
  const diagnostics = await page.evaluate(() => ({
    emulator: Boolean(window.EJS_emulator),
    gameManager: Boolean(window.EJS_emulator?.gameManager),
    crossOriginIsolated: window.crossOriginIsolated,
    sharedArrayBuffer: typeof SharedArrayBuffer,
    webgl2: Boolean(document.createElement("canvas").getContext("webgl2")),
    emulatorKeys: window.EJS_emulator ? Object.keys(window.EJS_emulator).filter(key => /ready|load|start|core|game|error|text|config/i.test(key)) : [],
    emulatorState: window.EJS_emulator ? {
      core: window.EJS_emulator.getCore?.(),
      system: window.EJS_emulator.config?.system,
      failedToStart: window.EJS_emulator.failedToStart,
      started: window.EJS_emulator.started,
      text: window.EJS_emulator.textElem?.innerText
    } : null,
    canvases: document.querySelectorAll("canvas").length,
    scripts: [...document.scripts].map(script => script.src),
    resources: performance.getEntriesByType("resource").map(entry => ({ name: entry.name, duration: Math.round(entry.duration) }))
      .filter(entry => /emulatorjs|play-sessions/.test(entry.name))
  })).catch(() => ({ diagnostics: "page unavailable" }));
  throw new Error(`${error.message}\nplayer status: ${statusText}\ndiagnostics: ${JSON.stringify(diagnostics)}\nconsole errors:\n${consoleErrors.join("\n")}\nrequest failures:\n${requestFailures.join("\n")}`,
    { cause: error });
} finally {
  await browser.close();
  await cancelSession(session);
}
