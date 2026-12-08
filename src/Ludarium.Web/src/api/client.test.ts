// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, apiBlob, apiUpload, clearToken, errorMessage, readToken, storeToken, tokenKey } from "./client";

/**
 * Where the administrator token lives.
 *
 * The default is this tab only, so closing it signs out. Staying signed in is a deliberate choice on
 * a trusted device, and it must be the only thing that ever writes the token to durable storage.
 */
describe("administrator token storage", () => {
  afterEach(() => clearToken());

  it("keeps the token to one tab by default", () => {
    storeToken("secret", false);

    expect(sessionStorage.getItem(tokenKey)).toBe("secret");
    expect(localStorage.getItem(tokenKey)).toBeNull();
    expect(readToken()).toBe("secret");
  });

  it("remembers the token on a device only when asked", () => {
    storeToken("secret", true);

    expect(localStorage.getItem(tokenKey)).toBe("secret");
    expect(sessionStorage.getItem(tokenKey)).toBeNull();
    expect(readToken()).toBe("secret");
  });

  it("never leaves a copy behind when the choice changes", () => {
    storeToken("secret", true);
    storeToken("secret", false);

    expect(localStorage.getItem(tokenKey)).toBeNull();
    expect(sessionStorage.getItem(tokenKey)).toBe("secret");
  });

  it("signing out clears both stores", () => {
    storeToken("secret", true);
    clearToken();

    expect(readToken()).toBeNull();
    expect(localStorage.getItem(tokenKey)).toBeNull();
    expect(sessionStorage.getItem(tokenKey)).toBeNull();
  });
});

/** API failures surface the server's own explanation and keep the HTTP status. */
describe("API errors", () => {
  afterEach(() => vi.unstubAllGlobals());

  function respond(status: number, body: unknown, statusText = "Bad Request") {
    const fetch = vi.fn(async () =>
      new Response(body === undefined ? "not json" : JSON.stringify(body), { status, statusText, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetch);
    return fetch;
  }

  async function failureOf(request: Promise<unknown>) {
    const error = await request.then(() => undefined, (reason: unknown) => reason);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toBeInstanceOf(Error);
    return error as ApiError;
  }

  it("shows a plain { message } body instead of the bare status text", async () => {
    respond(400, { message: "Unknown scan mode. Use quick, deep or integrity." });

    const error = await failureOf(api("/libraries/1/scans", { method: "POST" }));

    expect(error.message).toBe("Unknown scan mode. Use quick, deep or integrity.");
    expect(error.status).toBe(400);
  });

  it("prefers problem detail, then message, then title", () => {
    expect(errorMessage({ detail: "detail", message: "message", title: "title" }, "fallback")).toBe("detail");
    expect(errorMessage({ message: "message", title: "title" }, "fallback")).toBe("message");
    expect(errorMessage({ title: "title" }, "fallback")).toBe("title");
    expect(errorMessage({ detail: " ", message: 42 }, "fallback")).toBe("fallback");
    expect(errorMessage("text", "")).toBe("The request failed.");
  });

  it("keeps the status of a conflict so callers can tell it apart", async () => {
    respond(409, { title: "A completed scan cannot be paused; only scans that are Discovering, Processing can.", state: "Completed" }, "Conflict");

    const error = await failureOf(api("/scans/1/pause", { method: "POST" }));

    expect(error.status).toBe(409);
    expect(error.message).toContain("completed scan cannot be paused");
    expect(error.body).toMatchObject({ state: "Completed" });
  });

  it("explains a bare reason phrase when the body is not JSON", async () => {
    respond(502, undefined, "Bad Gateway");

    const error = await failureOf(api("/system/status"));

    expect(error.message).toBe("Ludarium’s server is not responding right now. Check that it is running, then try again.");
    expect(error.status).toBe(502);
  });

  it("uploads and blob downloads report failures the same way", async () => {
    respond(413, { message: "Artwork exceeds the 10 MiB limit." }, "Payload Too Large");
    const upload = await failureOf(apiUpload("/games/1/artwork", new File([new Uint8Array([1])], "a.png", { type: "image/png" })));
    expect(upload.message).toBe("Artwork exceeds the 10 MiB limit.");
    expect(upload.status).toBe(413);

    respond(500, { title: "boom" }, "Internal Server Error");
    const blob = await failureOf(apiBlob("/exports/1"));
    expect(blob.status).toBe(500);
  });
});
