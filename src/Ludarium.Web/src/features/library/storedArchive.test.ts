import { beforeAll, describe, expect, it } from "vitest";

type StoredFile = { name: string; start: number; size: number };
declare global {
  // eslint-disable-next-line no-var
  var LudariumStoredArchive: { entries: (data: unknown) => StoredFile[] | null };
}

const text = (value: string) => new TextEncoder().encode(value);

/** A ZIP the way a forward-only writer produces it: sizes follow the data and the directory has them. */
function archive(files: { name: string; bytes: Uint8Array; method?: number; flags?: number; extra?: number }[]) {
  const parts: Uint8Array[] = [];
  const directory: Uint8Array[] = [];
  let offset = 0;
  const push = (part: Uint8Array) => { parts.push(part); offset += part.length; };
  for (const file of files) {
    const name = text(file.name);
    const extra = new Uint8Array(file.extra ?? 0);
    const localOffset = offset;
    const local = new DataView(new ArrayBuffer(30));
    local.setUint32(0, 0x04034b50, true);
    local.setUint16(6, 8 | (file.flags ?? 0), true);
    local.setUint16(8, file.method ?? 0, true);
    local.setUint16(26, name.length, true);
    local.setUint16(28, extra.length, true);
    push(new Uint8Array(local.buffer));
    push(name);
    push(extra);
    push(file.bytes);
    push(new Uint8Array(16));
    const entry = new DataView(new ArrayBuffer(46));
    entry.setUint32(0, 0x02014b50, true);
    entry.setUint16(8, 8 | (file.flags ?? 0), true);
    entry.setUint16(10, file.method ?? 0, true);
    entry.setUint32(20, file.bytes.length, true);
    entry.setUint32(24, file.bytes.length, true);
    entry.setUint16(28, name.length, true);
    entry.setUint32(42, localOffset, true);
    directory.push(new Uint8Array(entry.buffer), name);
  }
  const directoryOffset = offset;
  directory.forEach(push);
  const end = new DataView(new ArrayBuffer(22));
  end.setUint32(0, 0x06054b50, true);
  end.setUint16(10, files.length, true);
  end.setUint32(12, offset - directoryOffset, true);
  end.setUint32(16, directoryOffset, true);
  push(new Uint8Array(end.buffer));
  const result = new Uint8Array(offset);
  let at = 0;
  for (const part of parts) { result.set(part, at); at += part.length; }
  return result;
}

describe("stored archive", () => {
  beforeAll(async () => {
    // @ts-expect-error A plain script from public/, without type information.
    await import("../../../public/stored-archive.js");
  });

  it("finds each file's own bytes without copying them", () => {
    const zip = archive([
      { name: "Game.cue", bytes: text("FILE") },
      { name: "Game (Track 1).bin", bytes: new Uint8Array([1, 2, 3]), extra: 20 },
    ]);
    const files = globalThis.LudariumStoredArchive.entries(zip)!;

    expect(files.map((file) => file.name)).toEqual(["Game.cue", "Game (Track 1).bin"]);
    expect([...zip.subarray(files[1].start, files[1].start + files[1].size)]).toEqual([1, 2, 3]);
    expect(new TextDecoder().decode(zip.subarray(files[0].start, files[0].start + files[0].size))).toBe("FILE");
  });

  it("reads an archive inside a larger buffer", () => {
    const zip = archive([{ name: "a.bin", bytes: new Uint8Array([9]) }]);
    const outer = new Uint8Array(zip.length + 8);
    outer.set(zip, 8);
    const [file] = globalThis.LudariumStoredArchive.entries(outer.subarray(8))!;
    expect(zip[file.start]).toBe(9);
  });

  it.each([
    ["compressed", [{ name: "a.bin", bytes: new Uint8Array(4), method: 8 }]],
    ["encrypted", [{ name: "a.bin", bytes: new Uint8Array(4), flags: 1 }]],
    ["escaping its folder", [{ name: "../a.bin", bytes: new Uint8Array(4) }]],
    ["rooted", [{ name: "/a.bin", bytes: new Uint8Array(4) }]],
  ])("leaves a %s archive to the regular extractor", (_label, files) => {
    expect(globalThis.LudariumStoredArchive.entries(archive(files))).toBeNull();
  });

  it("refuses what is not a complete archive", () => {
    const zip = archive([{ name: "a.bin", bytes: new Uint8Array(4) }]);
    expect(globalThis.LudariumStoredArchive.entries(zip.subarray(0, zip.length - 30))).toBeNull();
    expect(globalThis.LudariumStoredArchive.entries(new Uint8Array(4))).toBeNull();
    expect(globalThis.LudariumStoredArchive.entries("zip")).toBeNull();
  });
});
