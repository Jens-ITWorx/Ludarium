import { useEffect, useRef, useState } from "react";
import type { Game, NativeRemotePlayerSession, NativeSaveDataRevision } from "../../api/types";
import { ApiError, api, bytes } from "../../api/client";
import { captureSaveData, listSaveData, restoreSaveData, sessionUrl } from "../../api/nativePlayers";
import { formatDate } from "../../i18n/format";

// In the interface language, not the operating system's, and resolved per render so a language
// switch applies at once.
const sessionTime = (value: string) => formatDate(value, { hour: "2-digit", minute: "2-digit" });
const revisionTime = (value: string) => formatDate(value, { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });

const platformNames: Record<string, string> = {
  switch: "Nintendo Switch",
  switch2: "Nintendo Switch 2",
  gamecube: "Nintendo GameCube",
  wii: "Nintendo Wii",
};

type Action = "pause-resume" | "fullscreen" | "save-state" | "load-state" | "stop";
const streamLabels = {
  waiting: "Waiting for the stream",
  connected: "Stream connected",
  disconnected: "Stream disconnected",
  ended: "Session ended",
  unavailable: "Stream status unavailable",
};

/**
 * The embedded shell for every isolated native player.
 *
 * Eden and Dolphin had a component each, and they drifted: only one of them recovered from an iframe
 * that never fires `load`, only one showed when the capability expires, and only one announced a
 * failed control action assertively. The shell is now one component and the differences it still has
 * come from the session the server issued.
 */
export function NativeRemotePlayer({ game, session, savestates, vaultBacked, onExit }: {
  game: Game;
  session: NativeRemotePlayerSession;
  savestates: boolean;
  vaultBacked: boolean;
  onExit: () => void;
}) {
  const shell = useRef<HTMLElement>(null);
  const exitButton = useRef<HTMLButtonElement>(null);
  const onExitRef = useRef(onExit);
  const [opening, setOpening] = useState(true);
  const [stream, setStream] = useState<keyof typeof streamLabels | null>(null);
  const [frameKey, setFrameKey] = useState(0);
  const [controlsOpen, setControlsOpen] = useState(false);
  const [paused, setPaused] = useState(false);
  const [notice, setNotice] = useState<{ text: string; failed: boolean } | null>(null);
  const [busy, setBusy] = useState("");
  const [revisions, setRevisions] = useState<NativeSaveDataRevision[] | null>(null);
  const emulator = session.emulator;

  useEffect(() => { onExitRef.current = onExit; }, [onExit]);

  useEffect(() => {
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    exitButton.current?.focus();
    const keyboard = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !document.fullscreenElement) onExitRef.current();
      if (event.key !== "Tab" || !shell.current) return;
      const focusable = [...shell.current.querySelectorAll<HTMLElement>('button:not([disabled]),a[href],[tabindex="0"]')];
      if (!focusable.length) return;
      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      }
    };
    addEventListener("keydown", keyboard);
    return () => {
      document.body.style.overflow = previousOverflow;
      removeEventListener("keydown", keyboard);
    };
  }, []);

  // A cross-origin player frame does not always fire load. Without this the shell used to sit on
  // "Connecting…" forever with no way back other than closing the session.
  useEffect(() => {
    setOpening(true);
    const fallback = window.setTimeout(() => setOpening(false), 8_000);
    return () => window.clearTimeout(fallback);
  }, [session.id, frameKey]);

  useEffect(() => {
    setStream(null);
    if (session.player !== "switch2") return;
    const controller = new AbortController();
    let nextPoll = 0;
    let connectedOnce = false;
    const poll = async () => {
      try {
        const data = await api<{ connected: boolean }>(`${sessionUrl(session.player, session.id)}/connection`,
          { signal: controller.signal });
        if (controller.signal.aborted || !data) return;
        if (data.connected) connectedOnce = true;
        setStream(data.connected ? "connected" : connectedOnce ? "disconnected" : "waiting");
      } catch (error) {
        if (controller.signal.aborted) return;
        if (error instanceof ApiError && error.status === 404) {
          setStream("ended");
          return;
        }
        setStream("unavailable");
      }
      nextPoll = window.setTimeout(() => void poll(), 4_000);
    };
    void poll();
    return () => {
      controller.abort();
      window.clearTimeout(nextPoll);
    };
  }, [session.id, session.player]);

  const connected = stream === "connected";
  const status = stream ? streamLabels[stream]
    : opening ? `Connecting to the isolated ${emulator}…` : "Player opened";

  const action = async (name: Action) => {
    setNotice(null);
    try {
      await api(`${sessionUrl(session.player, session.id)}/actions`, {
        method: "POST",
        body: JSON.stringify({ action: name }),
      });
      if (name === "pause-resume") setPaused((value) => !value);
      if (name === "save-state") setNotice({ text: `${emulator} state saved to the app-owned profile.`, failed: false });
      if (name === "load-state") setNotice({ text: `${emulator} state restored.`, failed: false });
      if (name === "stop") onExit();
    } catch (error) {
      setNotice({ text: error instanceof Error ? error.message : `The ${emulator} action failed.`, failed: true });
    }
  };

  // Restore points are only loaded once the operator opens the controls, so a player that is simply
  // being used never pays for a vault query.
  useEffect(() => {
    if (!controlsOpen || !vaultBacked || revisions !== null) return;
    const controller = new AbortController();
    listSaveData(session.player, session.gameId, { signal: controller.signal })
      .then((data) => { if (!controller.signal.aborted) setRevisions(data.revisions); })
      .catch(() => { if (!controller.signal.aborted) setRevisions([]); });
    return () => controller.abort();
  }, [controlsOpen, vaultBacked, revisions, session.player, session.gameId]);

  const capture = async () => {
    setNotice(null);
    setBusy("capture");
    try {
      const saved = await captureSaveData(session.player, session.gameId);
      setNotice({
        text: saved.capturedWhileRunning
          ? `${emulator} save data captured while the title is running. Save in-game first for a certain restore point.`
          : `${emulator} save data captured as a new vault revision.`,
        failed: false,
      });
      setRevisions(null);
    } catch (error) {
      setNotice({ text: error instanceof Error ? error.message : "The save data could not be captured.", failed: true });
    } finally {
      setBusy("");
    }
  };

  const restore = async (revision: NativeSaveDataRevision) => {
    setNotice(null);
    setBusy(revision.id);
    try {
      await restoreSaveData(session.player, session.gameId, revision.id);
      setNotice({
        text: `Restored revision ${revision.sequence}. Reload the title in ${emulator} to pick it up.`,
        failed: false,
      });
    } catch (error) {
      setNotice({ text: error instanceof Error ? error.message : "The save data could not be restored.", failed: true });
    } finally {
      setBusy("");
    }
  };

  return <section ref={shell} className="switch-player-shell" role="dialog" aria-modal="true"
    aria-label={`${game.title} ${emulator} player`}>
    <header className="switch-player-header">
      <div className="switch-player-identity">
        <span className="switch-player-mark" aria-hidden="true"><i /><i /></span>
        <span><small>REMOTE CONSOLE · {emulator.toUpperCase()}</small><strong data-l10n="off">{game.title}</strong></span>
      </div>
      <div className="switch-player-status" role="status">
        <i className={connected ? "connected" : ""} aria-hidden="true" />
        {status}
      </div>
      <div className="switch-player-actions">
        {session.externalUrl && <a className="button secondary compact" href={session.externalUrl} target="_blank" rel="noreferrer">Secure standalone</a>}
        {!opening && stream !== "ended" && <button className="secondary compact" onClick={() => setFrameKey((value) => value + 1)}>Reload player</button>}
        <button className="secondary compact" aria-expanded={controlsOpen} onClick={() => setControlsOpen((value) => !value)}>Controls</button>
        <button className="secondary compact" onClick={() => void shell.current?.requestFullscreen().catch(() => undefined)}>Full screen</button>
        <button ref={exitButton} className="switch-player-exit" onClick={onExit} aria-label={`Close ${emulator} player`}>×</button>
      </div>
    </header>
    <div className="switch-player-stage">
      {opening && !connected && <div className="switch-player-loading" aria-hidden="true">
        <span className="switch-loader-orbit"><i /><i /></span>
        <b>{`Preparing ${emulator}`}</b>
        <small>The exact read-only game is being started.</small>
      </div>}
      <iframe
        key={frameKey}
        title={`${game.title} — embedded ${emulator} player`}
        src={session.launchUrl}
        allow="autoplay; fullscreen; gamepad; screen-wake-lock"
        allowFullScreen
        sandbox="allow-same-origin allow-scripts allow-forms allow-pointer-lock allow-modals"
        onLoad={() => setOpening(false)}
      />
      {controlsOpen && <aside className="switch-player-controls" aria-label={`${emulator} player controls`}>
        <header><strong>Player controls</strong><button className="compact" onClick={() => setControlsOpen(false)} aria-label="Close controls">×</button></header>
        <p><b>Exact title</b><span>{session.exactGameLaunch
          ? `${game.title} was started automatically from its verified read-only artifact.`
          : `Exact-title launch is unavailable. Select ${game.title} inside ${emulator}.`}</span></p>
        <div className="switch-control-actions">
          <button onClick={() => void action("pause-resume")}>{paused ? "Resume" : "Pause"}</button>
          {savestates && <button onClick={() => void action("save-state")}>Save state</button>}
          {savestates && <button onClick={() => void action("load-state")}>Load state</button>}
          <button onClick={() => void action("fullscreen")}>Toggle {emulator} fullscreen</button>
          <button className="danger" onClick={() => void action("stop")}>Stop game</button>
        </div>
        <p><b>Gamepad</b><span>Connect a controller and focus the player. Selkies forwards it as player one; {emulator} applies your stored input profile.</span></p>
        <p><b>Save data</b><span>{session.saveMode === "native-and-savestate-persistent"
          ? `Native saves and ${emulator} savestates persist in Ludarium's app-owned profile; the source image is never modified.`
          : `Native in-game saves persist automatically in Ludarium's app-owned ${emulator} storage.`}</span></p>
        {!savestates && <p><b>Save states</b><span>{emulator} does not expose portable emulator savestates. Ludarium will not claim or simulate unsupported state capture.</span></p>}
        {vaultBacked && <div className="switch-control-actions">
          <button disabled={busy !== ""} onClick={() => void capture()}>
            {busy === "capture" ? "Capturing…" : "Capture save data to the vault"}
          </button>
        </div>}
        {vaultBacked && <p><b>Vault</b><span>A capture stores this runtime's save directories as an immutable, SHA-256 evidenced revision. Save in-game first: a capture sees only what {emulator} has already written.</span></p>}
        {vaultBacked && revisions !== null && (revisions.length === 0
          ? <p><b>Restore points</b><span>No save data has been captured for this game yet.</span></p>
          : <div className="switch-restore-points">
            <b>Restore points</b>
            <ul aria-label={`${emulator} save data restore points`}>
              {revisions.map((revision) => <li key={revision.id}>
                <span>
                  <b>Revision {revision.sequence}{revision.current ? " · latest" : ""}</b>
                  <small>{revisionTime(revision.createdAt)} · {bytes(revision.length)} · {revision.sha256.slice(0, 12)}…</small>
                </span>
                <button disabled={busy !== ""} onClick={() => void restore(revision)}>
                  {busy === revision.id ? "Restoring…" : "Restore"}
                </button>
              </li>)}
            </ul>
          </div>)}
        {notice && <small role={notice.failed ? "alert" : "status"}>{notice.text}</small>}
      </aside>}
    </div>
    <footer>
      <span><i aria-hidden="true" />Source library protected · read-only</span>
      <span>{session.exactGameLaunch
        ? <><b data-l10n="off">{game.title}</b> launched directly in {emulator}.</>
        : <>Select <b data-l10n="off">{game.title}</b> inside {emulator}.</>}</span>
      <span>{(session.platform && platformNames[session.platform]) ?? emulator} · session expires {sessionTime(session.expiresAt)}</span>
    </footer>
  </section>;
}
