const status = document.getElementById("status");
const canvas = document.getElementById("outputCanvas");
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
  title.textContent = "The PS2 game could not start.";
  detail.textContent = String(message);
  status.append(title, detail);
};

if (!session || !/^[0-9a-f-]{36}$/i.test(session) || core !== "playjs" || !token) {
  fail("This play capability is incomplete or expired. Return to Ludarium and start a new session.");
} else {
  const contentUrl = `/api/v1/play-sessions/${session}/content?token=${encodeURIComponent(token)}`;

  class RemoteDiscImage {
    constructor(module, size) {
      this.module = module;
      this.size = size;
      this.pending = 0;
      this.failed = null;
    }
    read(destination, offset, size) {
      const end = offset + size;
      if (!Number.isSafeInteger(destination) || destination < 0 ||
          !Number.isSafeInteger(offset) || offset < 0 ||
          !Number.isSafeInteger(size) || size <= 0 || size > 32 * 1024 * 1024 ||
          end > this.size || destination + size > this.module.HEAPU8.byteLength) {
        this.failed = new Error("Play!.js requested an invalid or oversized disc range.");
        fail(this.failed.message);
        return;
      }
      this.pending += 1;
      fetch(contentUrl, { headers: { Range: `bytes=${offset}-${offset + size - 1}` }, cache: "no-store" })
        .then(async response => {
          if (response.status !== 206) throw new Error(`Disc range returned HTTP ${response.status}.`);
          const bytes = new Uint8Array(await response.arrayBuffer());
          if (bytes.byteLength !== size) throw new Error("Disc range length did not match the emulator request.");
          this.module.HEAPU8.set(bytes, destination);
        })
        .catch(error => {
          this.failed = error;
          fail(error instanceof Error ? error.message : "The disc stream failed.");
        })
        .finally(() => { this.pending -= 1; });
    }
    getFileSize() { return this.size; }
    isDone() { return this.pending === 0; }
  }

  const start = async () => {
    const { default: Play } = await import("/playjs/Play.js");
    const probe = await fetch(contentUrl, { headers: { Range: "bytes=0-0" }, cache: "no-store" });
    if (probe.status !== 206) throw new Error(`Disc capability returned HTTP ${probe.status}.`);
    await probe.arrayBuffer();
    const match = /^bytes 0-0\/(\d+)$/.exec(probe.headers.get("content-range") || "");
    const size = Number(match?.[1]);
    if (!Number.isSafeInteger(size) || size <= 0 || size > 8 * 1024 * 1024 * 1024)
      throw new Error("The disc size is invalid or exceeds the PS2 player limit.");

    const module = await Play({
      canvas,
      locateFile: path => `/playjs/${path}`,
      mainScriptUrlOrBlob: "/playjs/Play.js"
    });
    module.FS.mkdir("/work");
    const disc = new RemoteDiscImage(module, size);
    module.discImageDevice = disc;
    module.ccall("initVm", "", [], []);
    module.bootDiscImage((query.get("name") || "Ludarium PS2 game") + ".iso");
    window.LudariumPlay = { module, disc, size };

    const deadline = performance.now() + 90_000;
    const observe = () => {
      if (disc.failed) return;
      const frames = Number(module.getFrames?.() || 0);
      if (frames > 0) {
        document.body.dataset.started = "true";
        document.body.dataset.frames = String(frames);
        window.ludariumPlayerState("ready");
        status.remove();
        canvas.focus();
        return;
      }
      if (performance.now() >= deadline) return fail("The Play!.js core did not produce a frame before the startup deadline.");
      requestAnimationFrame(observe);
    };
    observe();
  };

  start().catch(error => fail(error instanceof Error ? error.message : "The PS2 runtime could not initialize."));
}
