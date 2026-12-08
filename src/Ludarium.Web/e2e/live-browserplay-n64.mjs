import assert from "node:assert/strict";
import { chromium } from "playwright";

const baseUrl = process.env.PLAYWRIGHT_BASE_URL;
const token = process.env.LUDARIUM_ADMIN_TOKEN;
const gameId = process.env.BROWSERPLAY_GAME_ID;
const expectedBytes = Number(process.env.BROWSERPLAY_BYTES);
const evidencePath = process.env.BROWSERPLAY_EVIDENCE_PATH;
const restoreEvidencePath = process.env.BROWSERPLAY_RESTORE_EVIDENCE_PATH;
assert.ok(baseUrl && token && gameId && expectedBytes > 0, "N64 gate environment is incomplete");

const apiHeaders = { Authorization: `Bearer ${token}` };
const capability = await (await fetch(`${baseUrl}/api/v1/games/${gameId}/play-capability`, { headers: apiHeaders })).json();
assert.equal(capability.available, true, JSON.stringify(capability));
assert.equal(capability.platform, "n64");
assert.equal(capability.core, "n64wasm");
assert.equal(capability.emulator, "Ludarium N64Wasm");
assert.equal(capability.automaticRestore, true);

const startSession = async () => {
  const response = await fetch(`${baseUrl}/api/v1/games/${gameId}/play-sessions`, { method: "POST", headers: apiHeaders });
  assert.equal(response.status, 201);
  return response.json();
};
const cancel = session => fetch(`${baseUrl}/api/v1/play-sessions/${session.id}`, { method: "DELETE", headers: apiHeaders });
const browser = await chromium.launch({ headless: true });
const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
const errors = [];
const failures = [];
page.on("console", message => { if (message.type() === "error") errors.push(message.text()); });
page.on("pageerror", error => errors.push(error.message));
page.on("requestfailed", request => failures.push(`${request.method()} ${request.url()}: ${request.failure()?.errorText}`));
let firstSession;
let restoredSession;
try {
  firstSession = await startSession();
  const launch = new URL(firstSession.launchUrl, baseUrl);
  assert.match(launch.pathname, /\/n64-player\.html$/);
  const capabilityToken = new URLSearchParams(launch.hash.slice(1)).get("token");
  const contentUrl = `${baseUrl}/api/v1/play-sessions/${firstSession.id}/content`;
  assert.equal((await fetch(contentUrl)).status, 404);
  const range = await fetch(`${contentUrl}?token=${capabilityToken}`, { headers: { Range: "bytes=0-15" } });
  assert.ok([200, 206].includes(range.status), `Unexpected ROM response ${range.status}`);
  if (range.status === 206) {
    assert.equal(range.headers.get("content-range"), `bytes 0-15/${expectedBytes}`);
  }
  const probe = new Uint8Array(await range.arrayBuffer());
  if (range.status === 200) assert.equal(probe.byteLength, expectedBytes);
  const magic = [...probe.slice(0, 4)];
  assert.ok([
    [0x80, 0x37, 0x12, 0x40],
    [0x37, 0x80, 0x40, 0x12],
    [0x40, 0x12, 0x37, 0x80]
  ].some(candidate => candidate.every((value, index) => value === magic[index])),
  `Invalid N64 byte-order magic ${magic.map(value => value.toString(16).padStart(2, "0")).join("")}`);

  await page.goto(launch.href, { waitUntil: "domcontentloaded" });
  await page.waitForFunction(() => document.body.dataset.started === "true", null, { timeout: 90_000 });
  await page.locator("#canvas").waitFor({ state: "visible" });
  const firstEvidence = await page.evaluate(() => ({
    isolated: crossOriginIsolated,
    webgl2: Boolean(document.getElementById("canvas")?.getContext("webgl2")),
    width: document.getElementById("canvas")?.width,
    height: document.getElementById("canvas")?.height,
    romBytes: window.LudariumN64?.romBytes
  }));
  assert.deepEqual(firstEvidence, { isolated: true, webgl2: true, width: 640, height: 480, romBytes: expectedBytes });

  const stateUpload = page.waitForResponse(response => response.request().method() === "PUT" &&
    response.url().includes(`/play-sessions/${firstSession.id}/data/SaveState`), { timeout: 60_000 });
  await page.locator("#save-state").click();
  assert.equal((await stateUpload).status(), 200);
  await page.waitForFunction(() => document.body.dataset.stateSaved === "true", null, { timeout: 10_000 });
  if (evidencePath) await page.screenshot({ path: evidencePath, fullPage: true });
  assert.equal((await cancel(firstSession)).status, 204);

  restoredSession = await startSession();
  const restoredLaunch = new URL(restoredSession.launchUrl, baseUrl);
  const restoreDownload = page.waitForResponse(response => response.request().method() === "GET" &&
    response.url().includes(`/play-sessions/${restoredSession.id}/data/SaveState`), { timeout: 60_000 });
  await page.goto(restoredLaunch.href, { waitUntil: "domcontentloaded" });
  assert.equal((await restoreDownload).status(), 200);
  await page.waitForFunction(() => document.body.dataset.started === "true" &&
    document.body.dataset.restoredState === "true", null, { timeout: 90_000 });
  if (restoreEvidencePath) await page.screenshot({ path: restoreEvidencePath, fullPage: true });
  assert.deepEqual(errors, []);
  assert.deepEqual(failures, []);
  console.log(`N64Wasm gate passed ROM=${expectedBytes} canvas=640x480 with bound savestate restore.`);
} catch (error) {
  const diagnostics = await page.evaluate(() => ({
    status: document.getElementById("status")?.innerText,
    started: document.body.dataset.started,
    restored: document.body.dataset.restoredState,
    stateSaved: document.body.dataset.stateSaved,
    runtime: Boolean(window.LudariumN64),
    resources: performance.getEntriesByType("resource").map(entry => entry.name).filter(name => /n64wasm|play-sessions/.test(name))
  })).catch(() => ({ page: "unavailable" }));
  throw new Error(`${error.message}\ndiagnostics=${JSON.stringify(diagnostics)}\nerrors=${errors.join("\n")}\nfailures=${failures.join("\n")}`, { cause: error });
} finally {
  if (restoredSession) await cancel(restoredSession);
  if (firstSession) await cancel(firstSession);
  await browser.close();
}
