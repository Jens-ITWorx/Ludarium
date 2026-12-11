import { useEffect, useRef, useState } from "react";
import { platformName } from "../../api/client";
import type { BrowserPlaySession, Game } from "../../api/types";

export function BrowserPlayer({ game, session, onExit }: {
  game: Game;
  session: BrowserPlaySession;
  onExit: () => void;
}) {
  const frame = useRef<HTMLIFrameElement>(null);
  const [attempt, setAttempt] = useState(0);
  const [state, setState] = useState<"connecting" | "starting" | "ready" | "error">("connecting");
  const [fullscreenFailed, setFullscreenFailed] = useState(false);
  const requiresTopLevelContext = session.core === "ppsspp";
  const emulatorJs = session.core !== "playjs" && session.core !== "n64wasm";

  useEffect(() => {
    if (requiresTopLevelContext) return;
    const receive = (event: MessageEvent) => {
      const source = frame.current?.contentWindow;
      if (!source || event.origin !== window.location.origin || event.source !== source ||
          event.data?.type !== "ludarium:player-state") return;
      const { state: reported } = event.data;
      if (reported === "starting" || reported === "ready" || reported === "error") setState(reported);
    };
    window.addEventListener("message", receive);
    return () => window.removeEventListener("message", receive);
  }, [requiresTopLevelContext]);

  useEffect(() => {
    if (requiresTopLevelContext || state === "ready" || state === "error") return;
    const timeout = window.setTimeout(() => setState("error"), state === "connecting" ? 15_000 : 120_000);
    return () => window.clearTimeout(timeout);
  }, [attempt, requiresTopLevelContext, state]);

  const retry = () => {
    setState("connecting");
    setFullscreenFailed(false);
    setAttempt((value) => value + 1);
  };
  const fullscreen = async () => {
    try {
      if (!frame.current?.requestFullscreen) throw new Error();
      await frame.current.requestFullscreen();
      setFullscreenFailed(false);
    } catch {
      setFullscreenFailed(true);
    }
  };
  return <section className="browser-player" aria-label={`Browser player for ${game.title}`}>
    <header>
      <p>{platformName(session.platform)} · {session.emulator}</p>
      <div className="inline-actions">
        {!requiresTopLevelContext && <button onClick={() => void fullscreen()} aria-label="Open player fullscreen">Fullscreen</button>}
        {!requiresTopLevelContext && <a className="button secondary" href={session.launchUrl} target="_blank" rel="noreferrer">Open separately</a>}
        <button className="danger" onClick={onExit}>Exit game</button>
      </div>
    </header>
    {requiresTopLevelContext ? <div className="player-handoff" role="status">
      <div><span className="eyebrow">Needs its own tab</span><h4>Open the PSP player in its own tab</h4><p>PPSSPP uses threaded WebAssembly, which browsers only enable in an isolated top-level page. Your read-only game and Ludarium save data stay protected.</p></div>
      <a className="button" href={session.launchUrl} target="_blank" rel="noreferrer">Open PSP player</a>
    </div> : <>
      {(state === "connecting" || state === "starting") && <div className="player-state" role="status"><b>{`Starting ${session.emulator}…`}</b></div>}
      {state === "ready" && <span className="visually-hidden" role="status">Player ready</span>}
      {state === "error" && <div className="player-state error" role="alert">
        <div><b>The browser player did not start.</b> <span>Try again or exit to start a new session.</span></div>
        <button type="button" onClick={retry}>Try again</button>
      </div>}
      {fullscreenFailed && <p className="player-state" role="status">Fullscreen is unavailable here. You can open the player separately.</p>}
      <iframe key={attempt} ref={frame} title={`${game.title} — ${session.emulator}`} src={session.launchUrl}
        sandbox="allow-scripts allow-same-origin allow-pointer-lock" allow="fullscreen; gamepad; autoplay"
        onLoad={() => frame.current?.contentWindow?.postMessage({ type: "ludarium:player-status" }, window.location.origin)}
        onError={() => setState("error")} />
    </>}
    <footer><span>{emulatorJs ? "Use the on-screen controls, a keyboard or a connected gamepad."
      : "This player requires a keyboard or a connected gamepad."}</span></footer>
  </section>;
}
