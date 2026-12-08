// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AppShell } from "./AppShell";
import type { Route } from "./routes";
import { useLocaleDocument } from "../i18n/locale";

const libraryRoute: Route = {
  page: "Library",
  section: "games",
  filter: "n64",
};

function ShellHarness() {
  const locale = useLocaleDocument();
  return <AppShell locale={locale} route={libraryRoute} status={null} onSignOut={() => undefined}><p>Library content</p></AppShell>;
}

describe("AppShell wayfinding", () => {
  afterEach(() => {
    cleanup();
    document.documentElement.classList.remove("controller-navigation");
    localStorage.removeItem("ludarium.language");
  });

  it("keeps global destinations stable and moves platform context into the breadcrumb", () => {
    render(<ShellHarness />);

    const primary = screen.getAllByRole("navigation", { name: "Primary navigation" })[0];
    expect(within(primary).getByRole("link", { name: "Home" })).toBeInTheDocument();
    expect(within(primary).getByRole("link", { name: "Library" })).toHaveAttribute("aria-current", "page");
    expect(within(primary).getByRole("link", { name: "Platforms" })).toBeInTheDocument();
    expect(within(primary).getByRole("link", { name: "Collections" })).toBeInTheDocument();
    expect(within(primary).queryByRole("link", { name: "Playability" })).not.toBeInTheDocument();
    expect(within(primary).queryByRole("link", { name: "Windows archive" })).not.toBeInTheDocument();
    expect(within(primary).queryByRole("link", { name: "Advanced files" })).not.toBeInTheDocument();
    expect(within(primary).queryByRole("navigation", { name: "Library platforms" })).not.toBeInTheDocument();

    const breadcrumb = screen.getByRole("navigation", { name: "Breadcrumb" });
    expect(within(breadcrumb).getByRole("link", { name: "Home" })).toBeInTheDocument();
    expect(within(breadcrumb).getByRole("link", { name: "Library" })).toBeInTheDocument();
    expect(within(breadcrumb).getByText("Nintendo 64")).toHaveAttribute("aria-current", "page");
  });

  it("offers five mobile actions and returns focus when the More sheet closes", async () => {
    render(<ShellHarness />);

    const mobile = screen.getAllByRole("navigation", { name: "Primary navigation" })[1];
    expect(within(mobile).getAllByRole("link")).toHaveLength(3);
    expect(within(mobile).getAllByRole("button")).toHaveLength(2);

    const more = within(mobile).getByRole("button", { name: "More" });
    fireEvent.click(more);
    expect(screen.getByRole("dialog", { name: "More in Ludarium" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: "Close navigation menu" })).toHaveFocus());

    fireEvent.keyDown(window, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "More in Ludarium" })).not.toBeInTheDocument());
    await waitFor(() => expect(more).toHaveFocus());
  });

  it("persists an English and Dutch language choice", async () => {
    render(<ShellHarness />);

    fireEvent.click(screen.getByRole("button", { name: "NL" }));
    await waitFor(() => expect(screen.getAllByRole("link", { name: "Start" }).length).toBeGreaterThan(0));
    expect(localStorage.getItem("ludarium.language")).toBe("nl");
    expect(document.documentElement.lang).toBe("nl");

    fireEvent.click(screen.getByRole("button", { name: "EN" }));
    await waitFor(() => expect(screen.getAllByRole("link", { name: "Home" }).length).toBeGreaterThan(0));
    expect(localStorage.getItem("ludarium.language")).toBe("en");
  });

  it("skips to the content without changing the route", () => {
    history.replaceState(null, "", "#Library?view=games");
    render(<ShellHarness />);
    const skip = screen.getByRole("link", { name: "Skip to content" });
    fireEvent.click(skip);
    expect(document.getElementById("content")).toHaveFocus();
    expect(location.hash).toBe("#Library?view=games");
  });

  it("opens an account panel instead of signing out on the first click", async () => {
    const signOut = vi.fn();
    function Harness() {
      const locale = useLocaleDocument();
      return <AppShell locale={locale} route={libraryRoute} status={null} onSignOut={signOut}><p>Library content</p></AppShell>;
    }
    render(<Harness />);
    const account = screen.getByRole("button", { name: "Account and preferences" });
    fireEvent.click(account);
    expect(signOut).not.toHaveBeenCalled();
    const panel = screen.getByRole("region", { name: "Account and preferences" });
    expect(account).toHaveAttribute("aria-expanded", "true");

    fireEvent.click(within(panel).getByRole("button", { name: "Light" }));
    expect(localStorage.getItem("ludarium.theme")).toBe("light");
    expect(within(panel).getByRole("button", { name: "Light" })).toHaveAttribute("aria-pressed", "true");

    fireEvent.keyDown(window, { key: "Escape" });
    await waitFor(() => expect(screen.queryByRole("region", { name: "Account and preferences" })).not.toBeInTheDocument());
    await waitFor(() => expect(account).toHaveFocus());

    fireEvent.click(account);
    fireEvent.click(screen.getByRole("button", { name: "Sign out" }));
    expect(signOut).toHaveBeenCalledTimes(1);
    localStorage.removeItem("ludarium.theme");
  });
});
