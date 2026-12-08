import { useEffect, useRef } from "react";
import type { ReactNode } from "react";
import { Icon } from "./Icon";
let overlayCounter = 0;

export function Overlay({
  title,
  onClose,
  children,
  kind = "drawer",
  returnFocus,
  localizeTitle = true,
}: {
  title: string;
  onClose: () => void;
  children: ReactNode;
  kind?: "drawer" | "dialog";
  returnFocus?: HTMLElement | null;
  localizeTitle?: boolean;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose);
  const returnFocusRef = useRef(returnFocus);
  useEffect(() => { onCloseRef.current = onClose; }, [onClose]);
  useEffect(() => { returnFocusRef.current = returnFocus; }, [returnFocus]);
  // A fixed id would repeat if two overlays were ever open, leaving both titles ambiguous.
  const titleId = useRef(`overlay-title-${++overlayCounter}`);
  useEffect(() => {
    const previous = document.body.style.overflow;
    const hiddenSiblings: Array<{ element: HTMLElement; inert: boolean; ariaHidden: string | null }> = [];
    let branch: HTMLElement | null = ref.current;
    while (branch?.parentElement) {
      const parent: HTMLElement = branch.parentElement;
      for (const sibling of parent.children) {
        if (!(sibling instanceof HTMLElement) || sibling === branch) continue;
        hiddenSiblings.push({ element: sibling, inert: sibling.inert, ariaHidden: sibling.getAttribute("aria-hidden") });
        sibling.inert = true;
        sibling.setAttribute("aria-hidden", "true");
      }
      branch = parent;
      if (parent === document.body) break;
    }
    document.body.style.overflow = "hidden";
    ref.current?.focus();
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") onCloseRef.current();
      if (e.key === "Tab" && ref.current) {
        const focusable = [
          ...ref.current.querySelectorAll<HTMLElement>(
            'button:not([disabled]),a[href],input:not([disabled]),select:not([disabled]),summary,[tabindex="0"]',
          ),
        ];
        if (!focusable.length) return;
        const first = focusable[0];
        const last = focusable[focusable.length - 1];
        if (e.shiftKey && document.activeElement === first) {
          e.preventDefault();
          last.focus();
        } else if (!e.shiftKey && document.activeElement === last) {
          e.preventDefault();
          first.focus();
        }
      }
    };
    addEventListener("keydown", key);
    return () => {
      document.body.style.overflow = previous;
      removeEventListener("keydown", key);
      for (const { element, inert, ariaHidden } of hiddenSiblings.reverse()) {
        element.inert = inert;
        if (ariaHidden === null) element.removeAttribute("aria-hidden");
        else element.setAttribute("aria-hidden", ariaHidden);
      }
      returnFocusRef.current?.focus();
    };
  }, []);
  return (
    <div
      className="overlay"
      role="presentation"
      onMouseDown={(e) => e.target === e.currentTarget && onClose()}
    >
      <section
        className={kind}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId.current}
        tabIndex={-1}
        ref={ref}
      >
        <header>
          <h2 id={titleId.current} data-l10n={localizeTitle ? undefined : "off"}>{title}</h2>
          <button className="icon-button" aria-label="Close" onClick={onClose}>
            <Icon name="close" />
          </button>
        </header>
        <div className="overlay-body">{children}</div>
      </section>
    </div>
  );
}
export function Empty({
  title,
  text,
  action,
  visual = "archive",
}: {
  title: string;
  text: string;
  action?: ReactNode;
  visual?: "archive" | "library" | "attention" | "activity";
}) {
  return (
    <div className={`empty empty-${visual}`}>
      <div className="empty-visual" aria-hidden="true">
        {visual === "library" ? <><i /><i /><i /><b>+</b></> : visual === "attention" ? <><i /><b>?</b><i /></> : visual === "activity" ? <><i /><i /><i /><i /></> : <b>L</b>}
      </div>
      <h3>{title}</h3>
      <p>{text}</p>
      {action}
    </div>
  );
}
export function Loading() {
  return (
    <div className="loading" role="status">
      <i />
      <span>Loading…</span>
    </div>
  );
}
export function LoadFailure({
  title = "This section is temporarily unavailable",
  text,
  onRetry,
}: {
  title?: string;
  text: string;
  onRetry: () => void;
}) {
  return (
    <Empty
      title={title}
      text={text}
      action={<button className="primary" onClick={onRetry}>Try again</button>}
    />
  );
}
