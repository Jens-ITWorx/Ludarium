import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { Login } from "./Login";
import { readToken, tokenKey } from "../api/client";
import { useLocaleDocument } from "../i18n/locale";

function Harness({ onAuthenticated = () => undefined }: { onAuthenticated?: () => void }) {
  const locale = useLocaleDocument();
  return <Login locale={locale} onAuthenticated={onAuthenticated} />;
}
const json = (status: number, body: unknown) => Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));

function serve(routes: Record<string, () => Promise<Response>>) {
  const calls: Array<{ url: string; init?: RequestInit }> = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    calls.push({ url, init });
    const route = routes[`${init?.method ?? "GET"} ${url}`];
    return route ? route() : Promise.reject(new Error(`Unexpected request: ${url}`));
  }));
  return calls;
}

describe("Login with a password", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    sessionStorage.clear();
    localStorage.clear();
  });

  it("asks for the token while no password has been set", async () => {
    serve({ "GET /api/v1/auth/methods": () => json(200, { password: false }) });
    render(<Harness />);
    await waitFor(() => expect(fetch).toHaveBeenCalled());
    expect(screen.getByLabelText("Administrator token")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Sign in with your password" })).not.toBeInTheDocument();
  });

  it("asks for the password once one is set, and keeps the token one click away", async () => {
    serve({ "GET /api/v1/auth/methods": () => json(200, { password: true }) });
    render(<Harness />);
    expect(await screen.findByLabelText("Password")).toHaveAttribute("type", "password");
    fireEvent.click(screen.getByRole("button", { name: "Sign in with the administrator token" }));
    expect(screen.getByLabelText("Administrator token")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Sign in with your password" }));
    expect(screen.getByLabelText("Password")).toBeInTheDocument();
  });

  it("stores the session key, never the password, and opens the library", async () => {
    const calls = serve({
      "GET /api/v1/auth/methods": () => json(200, { password: true }),
      "POST /api/v1/auth/login": () => json(200, { token: "lds_session-key", expiresAt: "2026-12-12T09:00:00Z" }),
      "GET /api/v1/system/status": () => json(200, { games: 3 }),
    });
    const opened = vi.fn();
    render(<Harness onAuthenticated={opened} />);
    fireEvent.change(await screen.findByLabelText("Password"), { target: { value: "four quiet grey herons" } });
    fireEvent.click(screen.getByRole("button", { name: "Open Ludarium" }));
    await waitFor(() => expect(opened).toHaveBeenCalled());

    expect(readToken()).toBe("lds_session-key");
    expect(sessionStorage.getItem(tokenKey)).toBe("lds_session-key");
    const login = calls.find((call) => call.url.endsWith("/auth/login"))!;
    expect(JSON.parse(String(login.init?.body))).toEqual({ password: "four quiet grey herons", remember: false });
    expect(new Headers(login.init?.headers).get("Authorization")).toBeNull();
    const status = calls.find((call) => call.url.endsWith("/system/status"))!;
    expect(new Headers(status.init?.headers).get("Authorization")).toBe("Bearer lds_session-key");
  });

  it("ends the new session on the server when the library cannot be opened after signing in", async () => {
    const calls = serve({
      "GET /api/v1/auth/methods": () => json(200, { password: true }),
      "POST /api/v1/auth/login": () => json(200, { token: "lds_session-key", expiresAt: "2026-12-12T09:00:00Z" }),
      "GET /api/v1/system/status": () => json(500, { title: "Unexpected error", detail: "The library could not be read." }),
      "POST /api/v1/auth/logout": () => Promise.resolve(new Response(null, { status: 204 })),
    });
    render(<Harness />);
    fireEvent.change(await screen.findByLabelText("Password"), { target: { value: "four quiet grey herons" } });
    fireEvent.click(screen.getByRole("button", { name: "Open Ludarium" }));
    expect(await screen.findByRole("alert")).toBeInTheDocument();

    expect(readToken()).toBeNull();
    const logout = calls.find((call) => call.url.endsWith("/auth/logout"));
    expect(new Headers(logout?.init?.headers).get("Authorization")).toBe("Bearer lds_session-key");
  });

  it("shows the reason the server gave for a refusal and stores nothing", async () => {
    serve({
      "GET /api/v1/auth/methods": () => json(200, { password: true }),
      "POST /api/v1/auth/login": () => json(401, { title: "Sign-in failed", detail: "That password is not correct. The administrator token still works." }),
    });
    render(<Harness />);
    fireEvent.change(await screen.findByLabelText("Password"), { target: { value: "not-the-password" } });
    fireEvent.click(screen.getByRole("button", { name: "Open Ludarium" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("That password is not correct.");
    expect(readToken()).toBeNull();
  });
});
