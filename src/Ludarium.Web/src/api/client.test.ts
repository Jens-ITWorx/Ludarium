// @vitest-environment happy-dom
import { afterEach, describe, expect, it } from "vitest";
import { clearToken, readToken, storeToken, tokenKey } from "./client";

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
