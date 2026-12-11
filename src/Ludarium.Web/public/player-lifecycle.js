// Keep the latest state for a parent that starts listening after the frame loads.
(() => {
  let state = "starting";
  let subscribed = false;
  const notify = () => {
    if (subscribed) window.parent.postMessage({ type: "ludarium:player-state", state }, location.origin);
  };
  window.addEventListener("message", (event) => {
    if (window.parent === window || event.source !== window.parent || event.origin !== location.origin ||
      event.data?.type !== "ludarium:player-status") return;
    subscribed = true;
    notify();
  });
  window.ludariumPlayerState = (next) => {
    state = next;
    notify();
  };
})();
