// @vitest-environment happy-dom
import { useState } from "react";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { inertOutside, tabbable } from "./modal";
import { Overlay } from "./Overlay";
import { ConfirmDialog } from "./ConfirmDialog";

describe("tabbable", () => {
  afterEach(() => { document.body.innerHTML = ""; });

  it("includes text areas and leaves out hidden, disabled and programmatic-only elements", () => {
    document.body.innerHTML = `<div id="root">
      <button>First</button>
      <textarea aria-label="Note"></textarea>
      <input type="hidden" />
      <button disabled>Disabled</button>
      <button tabindex="-1">Programmatic</button>
      <button hidden>Hidden</button>
      <div style="display: none"><button>Collapsed</button></div>
      <details><summary>More</summary><button>Inside closed details</button></details>
      <a href="#x">Link</a>
    </div>`;
    const names = tabbable(document.getElementById("root")!).map((element) => element.textContent || element.getAttribute("aria-label"));
    expect(names).toEqual(["First", "Note", "More", "Link"]);
  });
});

describe("inertOutside", () => {
  afterEach(() => { document.body.innerHTML = ""; });

  it("also makes content that appears after the modal opened inert, and restores everything", async () => {
    document.body.innerHTML = `<div id="app"><main id="main"><section id="modal"></section></main><nav id="nav"></nav></div>`;
    const restore = inertOutside(document.getElementById("modal")!);
    expect(document.getElementById("nav")!.inert).toBe(true);

    const late = document.createElement("div");
    document.getElementById("main")!.append(late);
    await waitFor(() => expect(late.inert).toBe(true));
    expect(late).toHaveAttribute("aria-hidden", "true");

    restore();
    expect(late.inert).toBe(false);
    expect(late).not.toHaveAttribute("aria-hidden");
    expect(document.getElementById("nav")!.inert).toBe(false);
  });

  it("leaves a modal opened on top of another one usable", () => {
    document.body.innerHTML = `<div id="app"><section id="lower"></section><aside id="other"></aside></div>`;
    const restoreLower = inertOutside(document.getElementById("lower")!);
    const upper = document.createElement("section");
    document.getElementById("app")!.append(upper);
    const restoreUpper = inertOutside(upper);
    expect(upper.inert).toBe(false);
    expect(document.getElementById("lower")!.inert).toBe(true);

    restoreUpper();
    expect(document.getElementById("lower")!.inert).toBe(false);
    expect(document.getElementById("other")!.inert).toBe(true);
    restoreLower();
    expect(document.getElementById("other")!.inert).toBe(false);
  });
});

describe("Overlay focus", () => {
  afterEach(cleanup);

  it("asks the caller where focus goes when the original trigger is gone", () => {
    const lost = vi.fn();
    function Harness() {
      const [open, setOpen] = useState(true);
      const detached = document.createElement("button");
      return open ? <Overlay title="Details" onClose={() => setOpen(false)} returnFocus={detached} onFocusLost={lost}><p>Body</p></Overlay> : null;
    }
    render(<Harness />);
    fireEvent.click(screen.getByRole("button", { name: "Close" }));
    expect(lost).toHaveBeenCalledTimes(1);
  });
});

describe("ConfirmDialog", () => {
  afterEach(cleanup);

  it("starts on Cancel for a destructive action and keeps focus when the parent re-renders", () => {
    function Harness() {
      const [count, setCount] = useState(0);
      return <>
        <button onClick={() => setCount(count + 1)}>Rerender {count}</button>
        <ConfirmDialog request={{ title: "Delete it?", body: <p>Gone.</p>, confirmLabel: "Delete", destructive: true, onConfirm: () => undefined }} onClose={() => setCount(count)} />
      </>;
    }
    render(<Harness />);
    const cancel = screen.getByRole("button", { name: "Cancel" });
    expect(cancel).toHaveFocus();
    const confirm = screen.getByRole("button", { name: "Delete" });
    act(() => confirm.focus());
    act(() => { (document.querySelector("button") as HTMLButtonElement).click(); });
    expect(confirm).toHaveFocus();
  });

  it("starts on the confirming action when nothing is destroyed", () => {
    render(<ConfirmDialog request={{ title: "Resolve?", body: <p>Fine.</p>, confirmLabel: "Resolve", onConfirm: () => undefined }} onClose={() => undefined} />);
    expect(screen.getByRole("button", { name: "Resolve" })).toHaveFocus();
  });
});
