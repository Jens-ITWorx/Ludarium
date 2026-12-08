import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { SignInSettings } from "./SignInSettings";

const { apiMock } = vi.hoisted(() => ({ apiMock: vi.fn() }));
vi.mock("../../api/client", () => ({ api: (path: string, init?: RequestInit) => apiMock(path, init), clearToken: vi.fn() }));

const session = (current: boolean) => ({ id: current ? "s-1" : "s-2", createdAt: "2026-11-12T09:00:00Z", expiresAt: "2026-12-12T09:00:00Z", remembered: true, current });
const fill = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

describe("Sign-in settings", () => {
  // Braces matter: a function returned from beforeEach is called as its teardown.
  beforeEach(() => { apiMock.mockReset(); });
  afterEach(cleanup);

  it("lets a token sign-in set the first password without asking for an old one", async () => {
    apiMock.mockImplementation((path: string, init?: RequestInit) =>
      Promise.resolve(path === "/auth/sessions" && !init ? { passwordSet: false, signedInWith: "token", sessions: [] } : undefined));
    render(<SignInSettings />);
    expect(await screen.findByText("No password is set. You sign in with the administrator token.")).toBeInTheDocument();
    expect(screen.queryByLabelText("Current password")).not.toBeInTheDocument();

    fill("New password", "a-brand-new-secret-77");
    fill("Repeat the new password", "a-brand-new-secret-77");
    fireEvent.click(screen.getByRole("button", { name: "Set password" }));

    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/auth/password", expect.objectContaining({ method: "PUT" })));
    const sent = apiMock.mock.calls.find(([path]) => path === "/auth/password")![1];
    expect(JSON.parse(sent.body)).toEqual({ newPassword: "a-brand-new-secret-77", currentPassword: null });
    expect(await screen.findByRole("status")).toHaveTextContent("Password set. Every device was signed out.");
  });

  it("does not send two passwords that differ", async () => {
    apiMock.mockResolvedValue({ passwordSet: false, signedInWith: "token", sessions: [] });
    render(<SignInSettings />);
    await screen.findByLabelText("New password");
    fill("New password", "a-brand-new-secret-77");
    fill("Repeat the new password", "a-brand-new-secret-78");
    fireEvent.click(screen.getByRole("button", { name: "Set password" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The two passwords are not the same.");
    expect(apiMock).not.toHaveBeenCalledWith("/auth/password", expect.anything());
  });

  it("asks for the current password when signed in with one, and signs out after the change", async () => {
    const signedOut = vi.fn();
    addEventListener("ludarium:unauthorized", signedOut);
    apiMock.mockImplementation((path: string, init?: RequestInit) =>
      Promise.resolve(path === "/auth/sessions" && !init ? { passwordSet: true, signedInWith: "password", sessions: [session(true), session(false)] } : undefined));
    render(<SignInSettings />);
    expect(await screen.findByText("Signed in on 2 devices.")).toBeInTheDocument();
    fill("Current password", "four quiet grey herons");
    fill("New password", "a-brand-new-secret-77");
    fill("Repeat the new password", "a-brand-new-secret-77");
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));
    await waitFor(() => expect(signedOut).toHaveBeenCalled());
    removeEventListener("ludarium:unauthorized", signedOut);
  });

  it("shows why the server refused a password", async () => {
    apiMock.mockImplementation(async (path: string, init?: RequestInit) => {
      if (path === "/auth/sessions" && !init) return { passwordSet: false, signedInWith: "token", sessions: [] };
      throw new Error("Choose a password of at least 12 characters.");
    });
    render(<SignInSettings />);
    await screen.findByLabelText("New password");
    fill("New password", "short");
    fill("Repeat the new password", "short");
    fireEvent.click(screen.getByRole("button", { name: "Set password" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Choose a password of at least 12 characters.");
  });

  it("signs out every device on request", async () => {
    apiMock.mockImplementation((path: string, init?: RequestInit) =>
      Promise.resolve(path === "/auth/sessions" && !init ? { passwordSet: true, signedInWith: "token", sessions: [session(false)] } : { ended: 1 }));
    render(<SignInSettings />);
    fireEvent.click(await screen.findByRole("button", { name: "Sign out everywhere" }));
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith("/auth/sessions", expect.objectContaining({ method: "DELETE" })));
    expect(await screen.findByRole("status")).toHaveTextContent("Every device was signed out.");
  });
});
