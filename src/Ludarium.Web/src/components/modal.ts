/**
 * Shared behaviour for every modal surface: which elements a keyboard can reach, how Tab wraps
 * inside the surface, and how everything outside it is made inert.
 *
 * Each surface used to carry its own selector list. They disagreed — one forgot textareas, another
 * counted hidden inputs and `tabindex="-1"` elements — so Tab could stop on a control nobody can see
 * or skip the note field in a confirmation.
 */
const candidates = [
  "a[href]", "area[href]", "button", "input", "select", "textarea", "summary", "iframe",
  "audio[controls]", "video[controls]", "[contenteditable]:not([contenteditable=\"false\"])", "[tabindex]",
].join(",");

function hiddenByStyle(element: Element, root: Element) {
  for (let node: Element | null = element; node && node !== root.parentElement; node = node.parentElement) {
    if (node instanceof HTMLElement && node.hidden) return true;
    const style = getComputedStyle(node);
    if (style.display === "none") return true;
    if (node === element && style.visibility === "hidden") return true;
  }
  return false;
}

/** The elements inside `root` that Tab can actually land on, in document order. */
export function tabbable(root: Element): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(candidates)].filter((element) => {
    const explicit = element.getAttribute("tabindex");
    if (explicit !== null ? Number(explicit) < 0 : element.tabIndex < 0 && element.tagName !== "SUMMARY") return false;
    if ((element as HTMLButtonElement).disabled) return false;
    if (element instanceof HTMLInputElement && element.type === "hidden") return false;
    if (element.closest("[inert]")) return false;
    // Inside a closed disclosure only its summary is reachable.
    const closed = element.closest("details:not([open])");
    if (closed && !(element.tagName === "SUMMARY" && element.parentElement === closed)) return false;
    return !hiddenByStyle(element, root);
  });
}

/** Keeps Tab and Shift+Tab inside `root`. Returns true when it moved focus itself. */
export function trapTab(event: KeyboardEvent | React.KeyboardEvent, root: Element | null) {
  if (event.key !== "Tab" || !root) return false;
  const focusable = tabbable(root);
  if (!focusable.length) {
    event.preventDefault();
    return true;
  }
  const first = focusable[0];
  const last = focusable[focusable.length - 1];
  const active = document.activeElement;
  const outside = !active || !root.contains(active);
  if (event.shiftKey && (active === first || active === root || outside)) {
    event.preventDefault();
    last.focus();
    return true;
  }
  if (!event.shiftKey && (active === last || outside)) {
    event.preventDefault();
    first.focus();
    return true;
  }
  return false;
}

type Original = { inert: boolean; ariaHidden: string | null };
/** Open modal surfaces, oldest first. Only the topmost connected one decides what is inert. */
const layers: HTMLElement[] = [];
/** Every element this module has made inert, with the state it had before any modal touched it. */
const marked = new Map<HTMLElement, Original>();
let observer: MutationObserver | null = null;

function topLayer() {
  for (let index = layers.length - 1; index >= 0; index -= 1)
    if (layers[index].isConnected) return layers[index];
  return undefined;
}

/** Whether `element` is the modal currently on top, i.e. the one keyboard handling belongs to. */
export function isTopLayer(element: Element | null) {
  return !!element && topLayer() === element;
}

function outsideOf(element: HTMLElement) {
  const outside = new Set<HTMLElement>();
  let branch: HTMLElement = element;
  while (branch.parentElement) {
    const parent: HTMLElement = branch.parentElement;
    for (const sibling of parent.children)
      if (sibling instanceof HTMLElement && sibling !== branch && sibling.tagName !== "SCRIPT" && sibling.tagName !== "STYLE")
        outside.add(sibling);
    if (parent === document.body) break;
    branch = parent;
  }
  return outside;
}

/**
 * Brings the page in line with the topmost modal: everything outside it inert and hidden from
 * assistive technology, everything else as it was before any modal opened. Recomputing from the
 * stack — instead of each modal restoring its own snapshot — keeps nested modals correct even when
 * they close in a different order than they opened.
 */
function sync() {
  const top = topLayer();
  const wanted = top ? outsideOf(top) : new Set<HTMLElement>();
  for (const [element, original] of marked) {
    if (wanted.has(element)) continue;
    element.inert = original.inert;
    if (original.ariaHidden === null) element.removeAttribute("aria-hidden");
    else element.setAttribute("aria-hidden", original.ariaHidden);
    marked.delete(element);
  }
  for (const element of wanted) {
    if (marked.has(element)) continue;
    marked.set(element, { inert: element.inert, ariaHidden: element.getAttribute("aria-hidden") });
    element.inert = true;
    element.setAttribute("aria-hidden", "true");
  }
  if (!layers.length) {
    observer?.disconnect();
    observer = null;
  } else if (!observer && typeof MutationObserver !== "undefined") {
    // Content mounted after a modal opened — a toast, a lazily loaded panel, a route's next chunk —
    // used to stay reachable behind it. Every structural change brings the page back in line.
    observer = new MutationObserver((mutations) => {
      if (mutations.some((mutation) => mutation.type === "childList")) sync();
    });
    observer.observe(document.body, { childList: true, subtree: true });
  }
}

/**
 * Makes every branch of the document outside `element` inert and hidden from assistive technology,
 * keeps doing so for content that appears later, and returns the function that restores it.
 * Nested modals stack: only the topmost one shapes the page, and the one beneath takes over again
 * when it closes.
 */
export function inertOutside(element: HTMLElement): () => void {
  layers.push(element);
  sync();
  return () => {
    const index = layers.lastIndexOf(element);
    if (index >= 0) layers.splice(index, 1);
    sync();
  };
}
