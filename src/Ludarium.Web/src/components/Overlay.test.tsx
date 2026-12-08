// @vitest-environment happy-dom
import { useState } from "react";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { Overlay } from "./Overlay";

function Harness() {
  const [open, setOpen] = useState(true);
  return <>
    <main>
      <button>Background action</button>
      {open && <Overlay title="Details" onClose={() => setOpen(false)}><button>Dialog action</button></Overlay>}
    </main>
    <nav aria-label="Primary"><a href="#Home">Home</a></nav>
  </>;
}

describe("Overlay", () => {
  afterEach(cleanup);

  it("makes every background branch inert while the modal is open and restores it on close", () => {
    render(<Harness />);

    const background = screen.getByText("Background action");
    const navigation = document.querySelector<HTMLElement>('nav[aria-label="Primary"]')!;
    expect(background).toHaveProperty("inert", true);
    expect(navigation).toHaveProperty("inert", true);
    expect(background).toHaveAttribute("aria-hidden", "true");
    expect(navigation).toHaveAttribute("aria-hidden", "true");
    expect(screen.getByRole("button", { name: "Dialog action" })).not.toHaveProperty("inert", true);

    fireEvent.click(screen.getByRole("button", { name: "Close" }));

    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Background action" })).toHaveProperty("inert", false);
    expect(screen.getByRole("navigation", { name: "Primary" })).not.toHaveAttribute("aria-hidden");
  });
});
