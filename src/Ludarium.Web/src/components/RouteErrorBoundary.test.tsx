// @vitest-environment happy-dom
import "@testing-library/jest-dom/vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { RouteErrorBoundary } from "./RouteErrorBoundary";

let shouldThrow = true;
function Workspace() {
  if (shouldThrow) throw new Error("render failed");
  return <p>Workspace ready</p>;
}

describe("RouteErrorBoundary", () => {
  afterEach(() => cleanup());

  it("keeps a failing workspace contained and recovers on retry", () => {
    const quiet = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const onRetry = vi.fn(() => { shouldThrow = false; });
    render(<nav aria-label="Primary navigation"><a href="#Home">Home</a></nav>);
    render(<RouteErrorBoundary area="Attention" onRetry={onRetry}><Workspace /></RouteErrorBoundary>);

    expect(screen.getByRole("heading", { name: "Attention couldn’t be displayed" })).toBeInTheDocument();
    expect(screen.getByRole("navigation", { name: "Primary navigation" })).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Try again" }));
    expect(onRetry).toHaveBeenCalledTimes(1);
    expect(screen.getByText("Workspace ready")).toBeInTheDocument();
    quiet.mockRestore();
  });

  it("explains a chunk that failed to download", () => {
    shouldThrow = true;
    const quiet = vi.spyOn(console, "error").mockImplementation(() => undefined);
    function MissingChunk(): never { throw new TypeError("Failed to fetch dynamically imported module: /assets/Attention.js"); }
    render(<RouteErrorBoundary area="Attention"><MissingChunk /></RouteErrorBoundary>);
    expect(screen.getByText(/could not be downloaded/)).toBeInTheDocument();
    quiet.mockRestore();
  });
});
