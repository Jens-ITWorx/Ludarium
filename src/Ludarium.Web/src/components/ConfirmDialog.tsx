import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";
import { inertOutside, isTopLayer, trapTab } from "./modal";

export type ConfirmRequest = {
  title: string;
  body: ReactNode;
  /** Label of the confirming control. Name the action, never "OK". */
  confirmLabel: string;
  destructive?: boolean;
  onConfirm: () => void | Promise<void>;
};

/**
 * The application's own confirmation, replacing `window.confirm`.
 *
 * A native confirm is unstyled, ignores the chosen theme, cannot explain consequences in more than
 * one flat paragraph and blocks the page while it is open. Every destructive action in Ludarium
 * deserves the same treatment as the rest of the interface: a focus-trapped dialog that names the
 * action on its button and says exactly what survives.
 */
export function ConfirmDialog({ request, onClose }: { request: ConfirmRequest; onClose: () => void }) {
  const dialog = useRef<HTMLDivElement>(null);
  const confirmButton = useRef<HTMLButtonElement>(null);
  const cancelButton = useRef<HTMLButtonElement>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const titleId = useRef(`confirm-${Math.random().toString(36).slice(2, 9)}`);

  const onCloseRef = useRef(onClose);
  useEffect(() => { onCloseRef.current = onClose; }, [onClose]);
  // A destructive confirmation starts on Cancel, so an Enter pressed out of habit cannot delete.
  const destructive = Boolean(request.destructive);
  useEffect(() => {
    const previousOverflow = document.body.style.overflow;
    const previouslyFocused = document.activeElement as HTMLElement | null;
    const restore = dialog.current ? inertOutside(dialog.current) : () => undefined;
    document.body.style.overflow = "hidden";
    (destructive ? cancelButton.current : confirmButton.current)?.focus();
    const keyboard = (event: KeyboardEvent) => {
      if (!isTopLayer(dialog.current)) return;
      if (event.key === "Escape") { event.stopPropagation(); onCloseRef.current(); return; }
      if (event.key === "Tab") { event.stopPropagation(); trapTab(event, dialog.current); }
    };
    addEventListener("keydown", keyboard, true);
    return () => {
      document.body.style.overflow = previousOverflow;
      removeEventListener("keydown", keyboard, true);
      restore();
      if (previouslyFocused?.isConnected) previouslyFocused.focus();
    };
    // Runs once per dialog: re-running on a new `onClose` identity used to steal focus back to the
    // confirm button on every parent render.
  }, []);

  const confirm = async () => {
    setBusy(true);
    setError("");
    try {
      await request.onConfirm();
      onClose();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "The action could not be completed.");
      setBusy(false);
    }
  };

  return (
    <div className="overlay confirm-overlay" role="presentation"
      onMouseDown={(event) => event.target === event.currentTarget && onClose()}>
      <div ref={dialog} className="confirm-dialog" role="alertdialog" aria-modal="true"
        aria-labelledby={titleId.current}>
        <h2 id={titleId.current}>{request.title}</h2>
        <div className="confirm-body">{request.body}</div>
        {error && <p className="error" role="alert">{error}</p>}
        <div className="dialog-actions">
          <button ref={cancelButton} type="button" className="secondary" disabled={busy} onClick={onClose}>Cancel</button>
          <button
            ref={confirmButton}
            type="button"
            className={request.destructive ? "danger" : "primary"}
            disabled={busy}
            onClick={() => void confirm()}
          >
            {busy ? "Working…" : request.confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
}

/** Holds at most one pending confirmation, so a surface only tracks the request itself. */
export function useConfirm() {
  const [request, setRequest] = useState<ConfirmRequest | null>(null);
  return {
    request,
    confirm: setRequest,
    dialog: request ? <ConfirmDialog request={request} onClose={() => setRequest(null)} /> : null,
  };
}
