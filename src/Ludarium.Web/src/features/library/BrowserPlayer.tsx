import { useRef, useState } from "react";
import { platformName } from "../../api/client";
import type { BrowserPlaySession, Game } from "../../api/types";

export function BrowserPlayer({ game, session, onExit }: {
  game: Game;
  session: BrowserPlaySession;
  onExit: () => void;
}) {
  const frame = useRef<HTMLIFrameElement>(null);
  const [state, setState] = useState<"connecting" | "ready" | "error">("connecting");
  const isPlayJs = session.core === "playjs";
  const requiresTopLevelContext = session.core === "ppsspp";
  return <section className="browser-player" aria-label={`Browser player for ${game.title}`}>
    <header>
      <div><span className="eyebrow">PLAYING IN BROWSER</span><h3 data-l10n="off">{game.title}</h3><p>{platformName(session.platform)} · {session.emulator} · core {session.core}</p></div>
      <div className="inline-actions">
        {!requiresTopLevelContext && <button onClick={() => void frame.current?.requestFullscreen().catch(() => undefined)} aria-label="Open player fullscreen">Fullscreen</button>}
        {!requiresTopLevelContext && <a className="button secondary" href={session.launchUrl} target="_blank" rel="noreferrer">Open separately</a>}
        <button className="danger" onClick={onExit}>Exit game</button>
      </div>
    </header>
    {requiresTopLevelContext ? <div className="player-handoff" role="status">
      <div><span className="eyebrow">ISOLATED PLAYER REQUIRED</span><h4>Open the PSP player in its own tab</h4><p>PPSSPP uses threaded WebAssembly, which browsers only enable in an isolated top-level page. Your read-only game and Ludarium save data stay protected.</p></div>
      <a className="button" href={session.launchUrl} target="_blank" rel="noreferrer">Open PSP player</a>
    </div> : <>
      {state === "connecting" && <div className="player-state" role="status"><b>{`Starting ${session.emulator}…`}</b><span>{`The bundled player is preparing the selected read-only ${isPlayJs ? "disc" : "ROM"}.`}</span></div>}
      {state === "error" && <div className="player-state error" role="alert"><b>The embedded player could not connect.</b><span>Open it separately or exit and try again.</span></div>}
      <iframe ref={frame} title={`${game.title} — ${session.emulator}`} src={session.launchUrl}
        sandbox="allow-scripts allow-same-origin allow-pointer-lock" allow="fullscreen; gamepad; autoplay"
        onLoad={() => setState("ready")} onError={() => setState("error")} />
    </>}
    <footer><span>Keyboard and connected gamepads are detected by the bundled player.</span><span>Source content remains read-only; Ludarium does not execute native files.</span></footer>
  </section>;
}
