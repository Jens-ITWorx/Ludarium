(() => {
  "use strict";
  const MAX_ROM_BYTES = 512 * 1024 * 1024;
  const MAX_STATE_BYTES = 64 * 1024 * 1024;
  const AUDIO_BUFFER_SIZE = 1024;
  const status = document.getElementById("status");
  const canvas = document.getElementById("canvas");
  const saveButton = document.getElementById("save-state");
  const loadButton = document.getElementById("load-state");
  const fullscreenButton = document.getElementById("fullscreen");
  const query = new URLSearchParams(location.search);
  const fragment = new URLSearchParams(location.hash.slice(1));
  const session = query.get("session");
  const core = query.get("core");
  const token = fragment.get("token");
  history.replaceState(null, "", location.pathname + location.search);

  let restoredState = null;
  let started = false;
  let audio = null;

  const setDetail = message => {
    const detail = status?.querySelector("span");
    if (detail) detail.textContent = message;
  };
  const fail = message => {
    window.ludariumPlayerState("error");
    if (!status) return;
    status.classList.add("error");
    status.replaceChildren();
    const title = document.createElement("b");
    const detail = document.createElement("span");
    title.textContent = "The Nintendo 64 game could not start.";
    detail.textContent = String(message);
    status.append(title, detail);
  };
  const scopedUrl = suffix => `/api/v1/play-sessions/${session}/${suffix}?token=${encodeURIComponent(token)}`;

  const readBytes = async (url, maximum, optional = false) => {
    const response = await fetch(url, { cache: "no-store" });
    if (optional && (response.status === 204 || response.status === 404)) {
      await response.arrayBuffer();
      return null;
    }
    if (!response.ok) throw new Error(`The scoped content request returned HTTP ${response.status}.`);
    const declared = Number(response.headers.get("content-length") || 0);
    if (declared > maximum) throw new Error("The scoped content exceeds the player limit.");
    const bytes = new Uint8Array(await response.arrayBuffer());
    if (!bytes.byteLength || bytes.byteLength > maximum) throw new Error("The scoped content is empty or exceeds the player limit.");
    return bytes;
  };

  const preserveState = async bytes => {
    if (!bytes?.byteLength || bytes.byteLength > MAX_STATE_BYTES) throw new Error("The savestate is empty or oversized.");
    const response = await fetch(scopedUrl("data/SaveState"), {
      method: "PUT", headers: { "Content-Type": "application/octet-stream" }, body: bytes
    });
    if (!response.ok) throw new Error(`Ludarium could not preserve the savestate (HTTP ${response.status}).`);
    restoredState = new Uint8Array(bytes);
    loadButton.disabled = false;
    document.body.dataset.stateSaved = "true";
  };

  const writeConfig = () => {
    const joy = [12, 13, 14, 15, 0, 2, 9, 4, 6, 5, 11, -1, -1, -1, -1];
    const keyboard = ["b", "n", "y", "h", "Enter", "i", "k", "j", "l", "a", "q", "e", "s", "d", "`", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight"];
    const flags = [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0];
    window.FS.writeFile("config.txt", [...joy, ...keyboard, ...flags].join("\r\n") + "\r\n");
    window.FS.writeFile("cheat.txt", "");
  };

  const initializeAudio = module => {
    const AudioContext = window.AudioContext || window.webkitAudioContext;
    if (!AudioContext) return null;
    const context = new AudioContext({ latencyHint: "interactive", sampleRate: 44100 });
    const gain = context.createGain();
    gain.gain.value = 0.5;
    gain.connect(context.destination);
    const source = context.createScriptProcessor(AUDIO_BUFFER_SIZE, 2, 2);
    const ring = new Int16Array(module.HEAP16.buffer, module._neilGetSoundBufferResampledAddress(), 64000);
    let read = 0;
    source.onaudioprocess = event => {
      const left = event.outputBuffer.getChannelData(0);
      const right = event.outputBuffer.getChannelData(1);
      const write = module._neilGetAudioWritePosition();
      for (let index = 0; index < AUDIO_BUFFER_SIZE; index++) {
        if (read !== write) {
          left[index] = ring[read] / 32768;
          right[index] = ring[read + 1] / 32768;
          read = (read + 2) % 64000;
        } else left[index] = right[index] = 0;
      }
      module._neil_set_buffer_remaining?.((write - read + 64000) % 64000);
    };
    source.connect(gain);
    const resume = () => context.resume().catch(() => {});
    window.addEventListener("pointerdown", resume, { passive: true });
    window.addEventListener("keydown", resume, { passive: true });
    return { context, source, gain };
  };

  const applyState = () => {
    if (!started || !restoredState) return;
    window.FS.writeFile("/savestate.gz", restoredState);
    window.Module._neil_unserialize();
    document.body.dataset.restoredState = "true";
  };

  const markStarted = () => {
    if (started) return;
    started = true;
    document.body.dataset.started = "true";
    saveButton.disabled = false;
    loadButton.disabled = !restoredState;
    const finish = () => {
      try {
        applyState();
        window.ludariumPlayerState("ready");
        status?.remove();
        canvas.focus();
      } catch {
        fail("The stored savestate could not be restored.");
      }
    };
    if (restoredState) setTimeout(finish, 250);
    else finish();
  };

  if (!session || !/^[0-9a-f-]{36}$/i.test(session) || core !== "n64wasm" || !token) {
    fail("This play capability is incomplete or expired. Return to Ludarium and start a new session.");
    return;
  }

  const start = async () => {
    setDetail("Loading the verified runtime, ROM and compatible Ludarium savestate…");
    const [rom, assets, state] = await Promise.all([
      readBytes(scopedUrl("content"), MAX_ROM_BYTES),
      readBytes("/n64wasm/assets.zip", 4 * 1024 * 1024),
      readBytes(scopedUrl("data/SaveState"), MAX_STATE_BYTES, true)
    ]);
    restoredState = state;

    window.myApp = {
      rivetsData: { inputController: { updateMobileControls() {} }, useZasCMobile: false },
      localCallback() {}, fullscreen() { canvas.requestFullscreen?.(); },
      SaveStateEvent() {
        try { preserveState(window.FS.readFile("/savestate.gz")).catch(error => fail(error.message)); }
        catch (error) { fail(error instanceof Error ? error.message : "The savestate could not be read."); }
      },
      ExportEepEvent() {}, ExportSraEvent() {}, ExportFlaEvent() {},
      saveCloud() { window.Module._neil_serialize(); }, loadCloud: applyState
    };
    window.Module = {
      noInitialRun: true,
      canvas,
      locateFile: path => `/n64wasm/${path}`,
      print(text) {
        console.log(text);
        if (String(text).includes("Starting R4300 emulator: Cached Interpreter")) markStarted();
      },
      printErr(text) { console.warn(text); },
      onAbort(reason) { fail(`The N64Wasm runtime aborted: ${reason || "unknown error"}.`); },
      onRuntimeInitialized() {
        try {
          window.FS.writeFile("assets.zip", assets);
          window.FS.writeFile("custom.v64", rom);
          writeConfig();
          audio = initializeAudio(window.Module);
          window.Module.callMain(["custom.v64"]);
          window.LudariumN64 = { module: window.Module, fs: window.FS, audio, romBytes: rom.byteLength };
        } catch (error) {
          fail(error instanceof Error ? error.message : "The N64Wasm runtime could not initialize.");
        }
      }
    };
    const loader = document.createElement("script");
    loader.src = "/n64wasm/n64wasm.js";
    loader.onerror = () => fail("The bundled N64Wasm runtime is unavailable.");
    document.body.appendChild(loader);
    setTimeout(() => { if (!started) fail("The N64 core did not start before the 90 second deadline."); }, 90_000);
  };

  saveButton.addEventListener("click", () => window.myApp?.saveCloud());
  loadButton.addEventListener("click", applyState);
  fullscreenButton.addEventListener("click", () => canvas.requestFullscreen?.());
  start().catch(error => fail(error instanceof Error ? error.message : "The Nintendo 64 runtime could not initialize."));
})();
