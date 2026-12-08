// Lists the files of a ZIP whose entries are stored uncompressed, the form Ludarium streams a disc set
// in. Their bytes are already in the archive, so nothing has to be unpacked. Anything else returns
// null and goes to the regular extractor: compression, encryption, ZIP64 or unexpected structure.
(() => {
  "use strict";
  const END_OF_DIRECTORY = 0x06054b50;
  const DIRECTORY_ENTRY = 0x02014b50;
  const LOCAL_ENTRY = 0x04034b50;
  const END_LENGTH = 22;
  const LOCAL_LENGTH = 30;
  const DIRECTORY_LENGTH = 46;

  const entries = (data) => {
    if (!(data instanceof Uint8Array) || data.byteLength < END_LENGTH) return null;
    const view = new DataView(data.buffer, data.byteOffset, data.byteLength);
    let end = -1;
    for (let at = data.byteLength - END_LENGTH; at >= 0 && at >= data.byteLength - END_LENGTH - 0xffff; at--) {
      if (view.getUint32(at, true) === END_OF_DIRECTORY) { end = at; break; }
    }
    if (end < 0) return null;
    const count = view.getUint16(end + 10, true);
    const offset = view.getUint32(end + 16, true);
    if (count === 0 || count === 0xffff || offset === 0xffffffff) return null;

    const decoder = new TextDecoder("utf-8", { fatal: true });
    const files = [];
    let at = offset;
    try {
      for (let index = 0; index < count; index++) {
        if (at + DIRECTORY_LENGTH > end || view.getUint32(at, true) !== DIRECTORY_ENTRY) return null;
        const encrypted = (view.getUint16(at + 8, true) & 1) !== 0;
        const method = view.getUint16(at + 10, true);
        const compressed = view.getUint32(at + 20, true);
        const size = view.getUint32(at + 24, true);
        const nameLength = view.getUint16(at + 28, true);
        const extraLength = view.getUint16(at + 30, true);
        const commentLength = view.getUint16(at + 32, true);
        const local = view.getUint32(at + 42, true);
        if (encrypted || method !== 0 || compressed !== size || size === 0xffffffff || local === 0xffffffff) return null;
        const name = decoder.decode(data.subarray(at + DIRECTORY_LENGTH, at + DIRECTORY_LENGTH + nameLength));
        if (!name || name.split(/[/\\]/).includes("..") || name.startsWith("/")) return null;

        if (local + LOCAL_LENGTH > end || view.getUint32(local, true) !== LOCAL_ENTRY) return null;
        const start = local + LOCAL_LENGTH + view.getUint16(local + 26, true) + view.getUint16(local + 28, true);
        if (start + size > offset) return null;
        files.push({ name, start, size });
        at += DIRECTORY_LENGTH + nameLength + extraLength + commentLength;
      }
    } catch {
      return null;
    }
    return files;
  };

  globalThis.LudariumStoredArchive = { entries };
})();
