import { useEffect, useRef, useState } from "react";

export type NavigationDirection = "up" | "down" | "left" | "right";

export type FocusRect = Pick<DOMRect, "left" | "right" | "top" | "bottom" | "width" | "height">;

export function directionalScore(current: FocusRect, candidate: FocusRect, direction: NavigationDirection) {
  const currentX = current.left + current.width / 2;
  const currentY = current.top + current.height / 2;
  const candidateX = candidate.left + candidate.width / 2;
  const candidateY = candidate.top + candidate.height / 2;
  const dx = candidateX - currentX;
  const dy = candidateY - currentY;
  const primary = direction === "left" ? -dx : direction === "right" ? dx : direction === "up" ? -dy : dy;
  if (primary <= 2) return Number.POSITIVE_INFINITY;
  const secondary = direction === "left" || direction === "right" ? Math.abs(dy) : Math.abs(dx);
  // Prefer the closest control in the requested direction while strongly favouring the same row/column.
  return primary + secondary * 2.25;
}

export function selectDirectionalIndex(current: FocusRect, candidates: FocusRect[], direction: NavigationDirection) {
  let best = -1;
  let score = Number.POSITIVE_INFINITY;
  candidates.forEach((candidate, index) => {
    const next = directionalScore(current, candidate, direction);
    if (next < score) {
      best = index;
      score = next;
    }
  });
  return best;
}

const focusSelector = [
  "a[href]",
  "button:not([disabled])",
  "input:not([disabled])",
  "select:not([disabled])",
  "textarea:not([disabled])",
  "[tabindex]:not([tabindex='-1'])",
].join(",");

function visibleFocusable(scope: ParentNode = document) {
  return [...scope.querySelectorAll<HTMLElement>(focusSelector)].filter((element) => {
    const style = getComputedStyle(element);
    const rect = element.getBoundingClientRect();
    return style.display !== "none" && style.visibility !== "hidden" && rect.width > 0 && rect.height > 0 &&
      !element.closest("[aria-hidden='true'],[inert]");
  });
}

function modalScope() {
  return document.querySelector<HTMLElement>("[role='dialog'][aria-modal='true']") ?? document;
}

function moveFocus(direction: NavigationDirection) {
  const scope = modalScope();
  const candidates = visibleFocusable(scope);
  if (!candidates.length) return;
  const current = document.activeElement instanceof HTMLElement && candidates.includes(document.activeElement)
    ? document.activeElement
    : null;
  if (!current) {
    const pageCandidates = candidates.filter((element) => element.closest("main .page"));
    const preferred = pageCandidates.length ? pageCandidates : candidates;
    (direction === "up" || direction === "left" ? preferred.at(-1) : preferred[0])?.focus();
    return;
  }
  if (current instanceof HTMLSelectElement && (direction === "left" || direction === "right")) {
    const step = direction === "left" ? -1 : 1;
    const next = Math.max(0, Math.min(current.options.length - 1, current.selectedIndex + step));
    if (next !== current.selectedIndex) {
      current.selectedIndex = next;
      current.dispatchEvent(new Event("change", { bubbles: true }));
    }
    return;
  }
  const index = selectDirectionalIndex(
    current.getBoundingClientRect(),
    candidates.map((element) => element.getBoundingClientRect()),
    direction,
  );
  if (index >= 0 && candidates[index] !== current) {
    candidates[index].focus({ preventScroll: true });
    candidates[index].scrollIntoView({ block: "nearest", inline: "nearest", behavior: "smooth" });
  }
}

function gameplayOwnsController() {
  return Boolean(document.querySelector(".browser-player, .switch-player-shell"));
}

function pressFocused() {
  const active = document.activeElement;
  if (active instanceof HTMLButtonElement || active instanceof HTMLAnchorElement || active instanceof HTMLInputElement)
    active.click();
}

function goBack() {
  const modal = document.querySelector("[role='dialog'][aria-modal='true']");
  if (modal) {
    dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    return;
  }
  if (location.hash && !location.hash.startsWith("#Home")) location.hash = "#Home";
}

type RepeatState = { command: string; nextAt: number };

export const gamepadPreferenceKey = "ludarium.gamepad";
export const gamepadPreferenceEvent = "ludarium:gamepad";

/**
 * Controller navigation is on unless it was turned off.
 *
 * A controller connected for something else would otherwise move the interface's focus with no way
 * to stop it, and the feature itself was invisible until a pad happened to be plugged in.
 */
export function gamepadNavigationEnabled() {
  try { return localStorage.getItem(gamepadPreferenceKey) !== "off"; }
  catch { return true; }
}

export function GamepadNavigation() {
  const [controller, setController] = useState("");
  const [active, setActive] = useState(false);
  const [enabled, setEnabled] = useState(gamepadNavigationEnabled);
  const previousButtons = useRef<boolean[]>([]);
  const repeat = useRef<RepeatState>({ command: "", nextAt: 0 });

  useEffect(() => {
    const sync = () => setEnabled(gamepadNavigationEnabled());
    addEventListener(gamepadPreferenceEvent, sync);
    return () => removeEventListener(gamepadPreferenceEvent, sync);
  }, []);

  useEffect(() => {
    if (!enabled) {
      setController("");
      document.documentElement.classList.remove("controller-navigation");
      return;
    }
    let frame = 0;
    let activeTimer = 0;
    let knownIndex = -1;
    const ping = () => {
      setActive(true);
      window.clearTimeout(activeTimer);
      activeTimer = window.setTimeout(() => setActive(false), 900);
    };
    const connected = (event: GamepadEvent) => {
      knownIndex = event.gamepad.index;
      setController(event.gamepad.id || "Gamepad");
      document.documentElement.classList.add("controller-navigation");
      if (!frame) frame = requestAnimationFrame(tick);
    };
    const disconnected = (event: GamepadEvent) => {
      if (event.gamepad.index === knownIndex) {
        knownIndex = -1;
        setController("");
        previousButtons.current = [];
        document.documentElement.classList.remove("controller-navigation");
        cancelAnimationFrame(frame);
        frame = 0;
      }
    };
    const tick = (now: number) => {
      const pads = navigator.getGamepads?.() ?? [];
      const pad = pads[knownIndex] ?? [...pads].find(Boolean) ?? null;
      if (pad && knownIndex !== pad.index) {
        knownIndex = pad.index;
        setController(pad.id || "Gamepad");
        document.documentElement.classList.add("controller-navigation");
      }
      if (pad && !gameplayOwnsController()) {
        const buttons = pad.buttons.map((button) => button.pressed);
        const edge = (index: number) => buttons[index] && !previousButtons.current[index];
        const x = Math.abs(pad.axes[0] ?? 0) > 0.62 ? pad.axes[0] : 0;
        const y = Math.abs(pad.axes[1] ?? 0) > 0.62 ? pad.axes[1] : 0;
        const direction: NavigationDirection | null = buttons[12] || y < 0 ? "up"
          : buttons[13] || y > 0 ? "down"
            : buttons[14] || x < 0 ? "left"
              : buttons[15] || x > 0 ? "right"
                : null;
        if (direction) {
          if (repeat.current.command !== direction || now >= repeat.current.nextAt) {
            moveFocus(direction);
            repeat.current = {
              command: direction,
              nextAt: now + (repeat.current.command === direction ? 115 : 330),
            };
            ping();
          }
        } else {
          repeat.current = { command: "", nextAt: 0 };
        }
        if (edge(0)) { pressFocused(); ping(); }
        if (edge(1)) { goBack(); ping(); }
        if (edge(9)) {
          dispatchEvent(new KeyboardEvent("keydown", { key: "k", ctrlKey: true, bubbles: true }));
          ping();
        }
        previousButtons.current = buttons;
      } else if (!pad) {
        previousButtons.current = [];
      }
      frame = pad ? requestAnimationFrame(tick) : 0;
    };
    addEventListener("gamepadconnected", connected);
    addEventListener("gamepaddisconnected", disconnected);
    if ([...(navigator.getGamepads?.() ?? [])].some(Boolean)) frame = requestAnimationFrame(tick);
    return () => {
      cancelAnimationFrame(frame);
      window.clearTimeout(activeTimer);
      removeEventListener("gamepadconnected", connected);
      removeEventListener("gamepaddisconnected", disconnected);
      document.documentElement.classList.remove("controller-navigation");
    };
  }, [enabled]);

  if (!enabled || !controller) return null;
  return <div className={`controller-status ${active ? "active" : ""}`} title={controller} role="status">
    <span className="controller-glyph" aria-hidden="true"><i /><i /><b /><b /></span>
    <span><strong>Controller ready</strong><small>D-pad move · A select · B home · Menu search</small></span>
  </div>;
}
