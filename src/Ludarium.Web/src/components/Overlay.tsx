import { BrandMark } from "./BrandMark";
import { useEffect, useRef } from "react";
import type { ReactNode } from "react";
import { Icon } from "./Icon";
import { inertOutside, isTopLayer, trapTab } from "./modal";
let overlayCounter = 0;

export function Overlay({
  title,
  onClose,
  children,
  kind = "drawer",
  returnFocus,
  localizeTitle = true,
  onFocusLost,
}: {
  title: string;
  onClose: () => void;
  children: ReactNode;
  kind?: "drawer" | "dialog";
  returnFocus?: HTMLElement | null;
  localizeTitle?: boolean;
  /** Called on close when `returnFocus` is gone, so the caller can choose where focus lands. */
  onFocusLost?: () => void;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose);
  const returnFocusRef = useRef(returnFocus);
  useEffect(() => { onCloseRef.current = onClose; }, [onClose]);
  const onFocusLostRef = useRef(onFocusLost);
  useEffect(() => { returnFocusRef.current = returnFocus; }, [returnFocus]);
  useEffect(() => { onFocusLostRef.current = onFocusLost; }, [onFocusLost]);
  // A fixed id would repeat if two overlays were ever open, leaving both titles ambiguous.
  const titleId = useRef(`overlay-title-${++overlayCounter}`);
  useEffect(() => {
    const previous = document.body.style.overflow;
    const restore = ref.current ? inertOutside(ref.current) : () => undefined;
    document.body.style.overflow = "hidden";
    ref.current?.focus({ preventScroll: true });
    const key = (e: KeyboardEvent) => {
      // A confirmation or a nested dialog on top owns the keyboard until it closes.
      if (!isTopLayer(ref.current)) return;
      if (e.key === "Escape") onCloseRef.current();
      else trapTab(e, ref.current);
    };
    addEventListener("keydown", key);
    return () => {
      document.body.style.overflow = previous;
      removeEventListener("keydown", key);
      restore();
      const target = returnFocusRef.current;
      if (target?.isConnected) target.focus({ preventScroll: true });
      else onFocusLostRef.current?.();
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
        {visual === "library" ? <><i /><i /><i /><b>+</b></> : visual === "attention" ? <><i /><b>?</b><i /></> : visual === "activity" ? <><i /><i /><i /><i /></> : <BrandMark size={44} />}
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

/**
 * A layout-shaped placeholder. A lone spinner told nobody what was coming and let the page jump
 * when it arrived; the skeleton holds the shape of the content it stands in for.
 */
export function Skeleton({
  variant,
  count = 6,
  label = "Loading…",
}: {
  variant: "covers" | "cards" | "rows";
  count?: number;
  label?: string;
}) {
  return (
    <div className={`skeleton skeleton-${variant}`} role="status" aria-busy="true">
      <span className="visually-hidden">{label}</span>
      {Array.from({ length: count }, (_, index) => (
        <span className="skeleton-item" aria-hidden="true" key={index}><i /><i /><i /></span>
      ))}
    </div>
  );
}

/**
 * A polite live region that stays mounted and only changes what it contains. A region that mounts
 * together with its message is often not announced at all, because assistive technology only
 * reports changes to a region it already knows about. While empty it takes no space.
 */
export function LiveRegion({ message, className = "", children }: { message?: string; className?: string; children?: ReactNode }) {
  return <div className={`live-region ${className}`.trim()} role="status" aria-live="polite" aria-atomic="true">{children ?? message ?? ""}</div>;
}
