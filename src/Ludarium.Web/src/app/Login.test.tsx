import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Login } from "./Login";
import { languageStorageKey, useLocaleDocument } from "../i18n/locale";

function LoginHarness() {
  const locale = useLocaleDocument();
  return <Login locale={locale} onAuthenticated={() => undefined} />;
}

describe("Login", () => {
  // The screen asks the server how to sign in; these tests are about a server with no password set.
  beforeEach(() => vi.stubGlobal("fetch", vi.fn(() => Promise.resolve(new Response(JSON.stringify({ password: false }), { status: 200 })))));
  afterEach(() => {
    vi.unstubAllGlobals();
    cleanup();
    localStorage.removeItem(languageStorageKey);
  });

  it("explains the private play-first boundary", () => {
    render(<LoginHarness />);

    expect(screen.getByRole("heading", { name: "Every console. One calm place to play." })).toBeInTheDocument();
    expect(screen.getByText("Launch supported games directly")).toBeInTheDocument();
    expect(screen.getByText("Libraries always stay read-only")).toBeInTheDocument();
    expect(screen.getByText(/No cloud account, telemetry or external login required/)).toBeInTheDocument();
  });

  it("keeps the token concealed unless explicitly revealed", () => {
    render(<LoginHarness />);
    const input = screen.getByLabelText("Administrator token");

    expect(input).toHaveAttribute("type", "password");
    fireEvent.click(screen.getByRole("button", { name: "Show token" }));
    expect(input).toHaveAttribute("type", "text");
    expect(screen.getByRole("button", { name: "Hide token" })).toHaveAttribute("aria-pressed", "true");
  });

  it("does not submit an empty or whitespace-only token", () => {
    render(<LoginHarness />);
    const submit = screen.getByRole("button", { name: "Open Ludarium" });

    expect(submit).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Administrator token"), { target: { value: "   " } });
    expect(submit).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Administrator token"), { target: { value: "candidate-token" } });
    expect(submit).toBeEnabled();
  });

  it("applies a stored language before authentication and can switch it back", () => {
    localStorage.setItem(languageStorageKey, "nl");
    render(<LoginHarness />);

    expect(screen.getByRole("heading", { name: "Elke console. Eén rustige plek om te spelen." })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "NL" })).toHaveAttribute("aria-pressed", "true");
    expect(screen.getByLabelText("Beheerderstoken")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "EN" }));
    expect(screen.getByRole("heading", { name: "Every console. One calm place to play." })).toBeInTheDocument();
    expect(localStorage.getItem(languageStorageKey)).toBe("en");
  });
});
