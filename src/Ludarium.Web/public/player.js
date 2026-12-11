(() => {
  "use strict";
  const status = document.getElementById("status");
  const query = new URLSearchParams(location.search);
  const fragment = new URLSearchParams(location.hash.slice(1));
  const session = query.get("session");
  const core = query.get("core");
  const token = fragment.get("token");
  history.replaceState(null, "", location.pathname + location.search);

  const fail = (message) => {
    window.ludariumPlayerState("error");
    status.classList.add("error");
    status.replaceChildren();
    const title = document.createElement("b");
    const detail = document.createElement("span");
    title.textContent = "The game could not start.";
    detail.textContent = String(message);
    status.append(title, detail);
  };
  if (!session || !/^[0-9a-f-]{36}$/i.test(session) || !core || !/^[a-z0-9_]+$/i.test(core) || !token) {
    fail("This play capability is incomplete or expired. Return to Ludarium and start a new session.");
    return;
  }

  window.EJS_player = "#game";
  window.EJS_core = core;
  window.EJS_gameName = (query.get("name") || "Ludarium game").replace(/[^a-z0-9 ._()-]/gi, "").slice(0, 120);
  window.EJS_gameUrl = `/api/v1/play-sessions/${session}/content?token=${encodeURIComponent(token)}`;
  if ((core === "pcsx_rearmed" || core === "mednafen_psx_hw") && query.get("firmware") === "1")
    window.EJS_biosUrl = `/api/v1/play-sessions/${session}/firmware?token=${encodeURIComponent(token)}`;
  window.EJS_pathtodata = "/emulatorjs/data/";
  window.EJS_color = "#79a9ff";
  window.EJS_backgroundColor = "#07090d";
  window.EJS_language = "en-US";
  window.EJS_disableAutoLang = true;
  window.EJS_startOnLoaded = true;
  window.EJS_threads = core === "ppsspp";
  window.EJS_alignStartButton = "center";
  const baseOptions = { "save-state-location": "browser", rewindEnabled: "enabled" };
  window.EJS_defaultOptions = baseOptions;
  window.EJS_Buttons = { exitEmulation: false };
  window.EJS_onGameError = (error) => fail(error instanceof Error ? error.message : "The emulator rejected this file.");
  let preserveQueue = Promise.resolve();
  const preserve = async (kind, data) => {
    if (!data || data.byteLength === 0) return;
    try {
      const response = await fetch(`/api/v1/play-sessions/${session}/data/${kind}?token=${encodeURIComponent(token)}`, {
        method: "PUT", headers: { "Content-Type": "application/octet-stream" }, body: data
      });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
    } catch (error) {
      console.error(`Ludarium could not preserve ${kind}`, error);
    }
  };
  const enqueuePreserve = (kind, data) => {
    preserveQueue = preserveQueue.then(() => preserve(kind, data));
  };
  window.EJS_onSaveSave = ({ save }) => enqueuePreserve("Save", save);
  window.EJS_onSaveState = ({ state }) => enqueuePreserve("SaveState", state);

  const restore = async (kind) => {
    const response = await fetch(`/api/v1/play-sessions/${session}/data/${kind}?token=${encodeURIComponent(token)}`, {
      headers: { Accept: "application/octet-stream" }, cache: "no-store"
    });
    if (response.status === 204 || response.status === 404) {
      await response.arrayBuffer();
      return null;
    }
    if (!response.ok) throw new Error(`Ludarium could not verify the stored ${kind.toLowerCase()} (HTTP ${response.status}).`);
    const length = Number(response.headers.get("content-length") || 0);
    if (length > 64 * 1024 * 1024) throw new Error(`The stored ${kind.toLowerCase()} exceeds the restore limit.`);
    const bytes = new Uint8Array(await response.arrayBuffer());
    if (!bytes.byteLength || bytes.byteLength > 64 * 1024 * 1024)
      throw new Error(`The stored ${kind.toLowerCase()} is empty or exceeds the restore limit.`);
    return bytes;
  };
  const cheats = async () => {
    const response = await fetch(`/api/v1/play-sessions/${session}/cheats?token=${encodeURIComponent(token)}`, {
      headers: { Accept: "application/json" }, cache: "no-store"
    });
    // Draining the empty body ends the request; abandoning it unread makes the browser cancel the
    // stream, which surfaces as an aborted request rather than the "no cheats here" this is.
    if (response.status === 204 || response.status === 404) { await response.arrayBuffer(); return []; }
    if (!response.ok) throw new Error(`Cheat catalog HTTP ${response.status}`);
    const result = await response.json();
    return Array.isArray(result.cheats) ? result.cheats
      .filter((cheat) => typeof cheat.name === "string" && typeof cheat.code === "string")
      .slice(0, 500).map((cheat) => [cheat.name, cheat.code]) : [];
  };
  const settings = async () => {
    const response = await fetch(`/api/v1/play-sessions/${session}/settings?token=${encodeURIComponent(token)}`, {
      headers: { Accept: "application/json" }, cache: "no-store"
    });
    if (!response.ok) throw new Error(`Emulator settings HTTP ${response.status}`);
    const result = await response.json();
    return result.options && typeof result.options === "object" ? result.options : {};
  };
  // EmulatorJS prefers what this browser stored for a game over its defaults, and stores every value it
  // has as soon as anything changes. What was set in Ludarium has to replace those copies to win.
  const overrideStoredSettings = (options) => {
    try {
      const suffix = `-${window.EJS_gameName}-settings`;
      for (let index = 0; index < localStorage.length; index++) {
        const key = localStorage.key(index);
        if (!key?.startsWith("ejs-") || !key.endsWith(suffix)) continue;
        const stored = JSON.parse(localStorage.getItem(key));
        if (!stored?.settings) continue;
        Object.assign(stored.settings, options);
        localStorage.setItem(key, JSON.stringify(stored));
      }
    } catch (error) {
      console.warn("Ludarium could not apply emulator settings over this browser's own", error);
    }
  };
  // A disc set arrives as an archive of stored files. EmulatorJS would hand it to its unzip worker, which
  // holds several copies and takes a browser tab down at about 600 MB, while the bytes are already there.
  // Anything else still goes to that worker.
  const readStoredArchives = () => {
    let compression;
    Object.defineProperty(window, "EJS_COMPRESSION", {
      configurable: true,
      get: () => compression,
      set: (value) => {
        compression = value;
        const extract = value.prototype.decompressFile;
        value.prototype.decompressFile = function (method, data, updateMsg, onFile) {
          const stored = method === "zip" && typeof onFile === "function" ? window.LudariumStoredArchive?.entries(data) : null;
          if (!stored) return extract.call(this, method, data, updateMsg, onFile);
          document.body.dataset.storedArchive = String(stored.length);
          const files = {};
          for (const file of stored) {
            onFile(file.name, data.subarray(file.start, file.start + file.size));
            files[file.name] = true;
          }
          return Promise.resolve(files);
        };
      }
    });
  };
  const applySave = (manager, bytes) => {
    const path = manager.getSaveFilePath();
    if (!path || !path.startsWith("/")) throw new Error("The selected core did not provide a contained save location.");
    const parts = path.split("/");
    let directory = "";
    for (let index = 0; index < parts.length - 1; index++) {
      if (!parts[index]) continue;
      directory += `/${parts[index]}`;
      if (!manager.FS.analyzePath(directory).exists) manager.FS.mkdir(directory);
    }
    if (manager.FS.analyzePath(path).exists) manager.FS.unlink(path);
    manager.FS.writeFile(path, bytes);
    manager.loadSaveFiles();
  };

  const start = async () => {
    const detail = status.querySelector("span");
    if (detail) detail.textContent = "Checking Ludarium for a compatible save and savestate…";
    const [savedGame, savedState, matchedCheats, options] = await Promise.all([
      restore("Save"), restore("SaveState"), cheats().catch((error) => { console.warn("Ludarium cheat lookup unavailable", error); return []; }),
      settings().catch((error) => { console.warn("Ludarium emulator settings unavailable", error); return {}; })
    ]);
    window.EJS_defaultOptions = { ...baseOptions, ...options };
    overrideStoredSettings(options);
    window.EJS_cheats = matchedCheats;
    document.body.dataset.cheatCount = String(matchedCheats.length);
    window.EJS_onGameStart = () => {
      try {
        const manager = window.EJS_emulator?.gameManager;
        if (!manager) throw new Error("The emulator did not expose its verified restore interface.");
        if (savedGame) {
          applySave(manager, savedGame);
          document.body.dataset.restoredSave = "true";
        }
        if (savedState) {
          manager.loadState(savedState);
          document.body.dataset.restoredState = "true";
        }
        document.body.dataset.restoreComplete = "true";
        window.ludariumPlayerState("ready");
        status.remove();
      } catch (error) {
        fail(error instanceof Error ? error.message : "Stored game data could not be restored safely.");
      }
    };
    readStoredArchives();
    const loader = document.createElement("script");
    loader.src = "/emulatorjs/data/loader.js";
    loader.onerror = () => fail("The bundled EmulatorJS runtime is unavailable.");
    document.body.appendChild(loader);
  };
  start().catch((error) => fail(error instanceof Error ? error.message : "Stored game data could not be checked."));
})();
