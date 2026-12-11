import { useEffect, useMemo, useRef, useState } from "react";
import { api, apiBlob, platformName } from "../api/client";
import type { Artifact, Game, Page, PlatformSummary, Release } from "../api/types";
import { href } from "../app/routes";
import { Icon } from "./Icon";
import { inertOutside, trapTab } from "./modal";
import { countOf } from "../i18n/format";
import { normalizeCoverPlatform, selectCoverPlatform } from "./retailCover";

type Result = {
  id: string;
  group: string;
  title: string;
  detail: string;
  target: string;
  game?: Game;
  platform?: string;
};

/**
 * Search across games, platforms and files.
 *
 * The results are a combobox listbox, not a list of buttons: focus stays in the input and the active
 * option is named by `aria-activedescendant`. Moving focus onto the options instead made Arrow keys
 * a one-way trip — a keyboard user could reach the first result and had no way to continue or return.
 */
export function GlobalSearch({ open, onClose, returnFocus }: {
  open: boolean;
  onClose: () => void;
  returnFocus?: HTMLElement | null;
}) {
  const [q, setQ] = useState("");
  const [games, setGames] = useState<Game[]>([]);
  const [releases, setReleases] = useState<Release[]>([]);
  const [files, setFiles] = useState<Artifact[]>([]);
  const [platforms, setPlatforms] = useState<PlatformSummary[]>([]);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [retry, setRetry] = useState(0);
  const [active, setActive] = useState(0);
  const input = useRef<HTMLInputElement>(null);
  const dialog = useRef<HTMLElement>(null);
  const listbox = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!open) return;
    const trigger = returnFocus ?? document.activeElement;
    const restore = dialog.current ? inertOutside(dialog.current) : () => undefined;
    input.current?.focus();
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    return () => {
      document.body.style.overflow = previousOverflow;
      restore();
      if (trigger instanceof HTMLElement && trigger.isConnected) trigger.focus({ preventScroll: true });
    };
  }, [open, returnFocus]);

  useEffect(() => {
    const term = q.trim();
    setFailed(false);
    if (!open || term.length < 2) {
      setBusy(false);
      setGames([]);
      setReleases([]);
      setFiles([]);
      return;
    }
    setBusy(true);
    const controller = new AbortController();
    const options = { signal: controller.signal };
    const timer = setTimeout(async () => {
      try {
        const query = `q=${encodeURIComponent(term)}&page=1&pageSize=8`;
        const [foundGames, foundFiles, foundPlatforms] = await Promise.all([
          api<Page<Game>>(`/games?${query}`, options),
          api<Page<Artifact>>(`/artifacts?${query}`, options),
          api<PlatformSummary[]>("/platforms", options),
        ]);
        const ids = foundGames.items.map((game) => game.id).join(",");
        const foundReleases = ids ? await api<Release[]>(`/releases?ids=${ids}`, options).catch(() => []) : [];
        if (controller.signal.aborted) return;
        setGames(foundGames.items);
        setReleases(foundReleases);
        setFiles(foundFiles.items);
        setPlatforms(foundPlatforms);
      } catch {
        if (!controller.signal.aborted) setFailed(true);
      } finally {
        if (!controller.signal.aborted) setBusy(false);
      }
    }, 180);
    return () => { controller.abort(); clearTimeout(timer); };
  }, [q, open, retry]);

  const results = useMemo<Result[]>(() => {
    const releasePlatforms = new Map<string, string[]>();
    for (const release of releases) {
      const values = releasePlatforms.get(release.gameId) ?? [];
      if (release.platform) values.push(release.platform);
      releasePlatforms.set(release.gameId, values);
    }
    const matchedPlatforms = platforms
      .filter((item) => platformName(item.platform).toLowerCase().includes(q.trim().toLowerCase()))
      .slice(0, 5);
    return [
      ...games.map((game) => {
        const platform = selectCoverPlatform(releasePlatforms.get(game.id) ?? []);
        return {
          id: `game-${game.id}`, group: "Games", title: game.title,
          detail: platform ? `Game · ${platformName(platform)}` : "Game",
          target: href("Library", "games", game.id), game, platform,
        };
      }),
      ...matchedPlatforms.map((item) => ({
        id: `platform-${item.platform}`, group: "Platforms", title: platformName(item.platform),
        detail: `${item.games} games`, target: href("Library", "platforms", item.platform),
      })),
      ...files.map((file) => ({
        id: `file-${file.id}`, group: "Files", title: file.relativePath.split("/").pop() ?? file.relativePath,
        detail: file.relativePath, target: href("Library", "files", file.id),
      })),
    ];
  }, [games, releases, platforms, files, q]);

  useEffect(() => { setActive(0); }, [q, results.length]);

  // The active option must stay visible while the caret never leaves the input.
  useEffect(() => {
    listbox.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: "nearest" });
  }, [active]);

  if (!open) return null;

  const go = (result: Result) => {
    if (result.game) sessionStorage.setItem("ludarium:selected-game", JSON.stringify(result.game));
    location.hash = result.target.slice(1);
    onClose();
  };

  const keyboard = (event: React.KeyboardEvent) => {
    if (event.key === "Tab") { trapTab(event, dialog.current); return; }
    if (event.key === "Escape") { event.stopPropagation(); onClose(); return; }
    if (event.target !== input.current || !expanded) return;
    if (event.key === "ArrowDown") { event.preventDefault(); setActive((index) => (index + 1) % results.length); }
    else if (event.key === "ArrowUp") { event.preventDefault(); setActive((index) => (index - 1 + results.length) % results.length); }
    else if (event.key === "Home") { event.preventDefault(); setActive(0); }
    else if (event.key === "End") { event.preventDefault(); setActive(results.length - 1); }
    else if (event.key === "Enter") { event.preventDefault(); go(results[active]); }
  };

  const expanded = q.trim().length >= 2 && !busy && !failed && results.length > 0;
  const announcement = q.trim().length < 2 ? "" : busy ? "Searching…"
    : failed ? "" : results.length ? `${countOf(results.length, "result", "results")} found` : "No matching games, platforms or files.";
  const groups = [...new Set(results.map((result) => result.group))];

  return (
    <div className="search-overlay" role="presentation"
      onMouseDown={(event) => event.target === event.currentTarget && onClose()}>
      <section ref={dialog} className="search-dialog" role="dialog" aria-modal="true"
        aria-label="Search Ludarium" onKeyDown={keyboard}>
        <div className="search-field-row">
          <Icon name="search" />
          <input
            ref={input}
            value={q}
            onChange={(event) => setQ(event.target.value)}
            placeholder="Search games, files, paths or hashes"
            aria-label="Search games, files, paths or hashes"
            role="combobox"
            aria-expanded={expanded}
            aria-controls="global-search-results"
            aria-autocomplete="list"
            aria-activedescendant={expanded ? results[active]?.id : undefined}
            autoComplete="off"
            enterKeyHint="search"
          />
          <button type="button" className="icon-button" aria-label="Close search" onClick={onClose}><Icon name="close" /></button>
        </div>
        <div ref={listbox} id="global-search-results" className="search-results"
          role={expanded ? "listbox" : undefined}
          aria-label={expanded ? "Search results" : undefined}>
          {q.trim().length < 2 ? (
            <p>Type at least two characters. Paste a hash to find an exact file.</p>
          ) : busy ? (
            <p>Searching…</p>
          ) : failed ? (
            <div className="search-error">
              <p role="alert">Search is temporarily unavailable.</p>
              <button type="button" onClick={() => { input.current?.focus(); setRetry((value) => value + 1); }}>Try again</button>
            </div>
          ) : !results.length ? (
            <p>No matching games, platforms or files.</p>
          ) : (
            groups.map((group) => (
              <div className="result-group" role="group" aria-label={group} key={group}>
                <span className="result-group-label" aria-hidden="true">{group}</span>
                {results.filter((result) => result.group === group).map((result) => {
                  const index = results.indexOf(result);
                  return (
                    <div
                      key={result.id}
                      id={result.id}
                      role="option"
                      aria-selected={index === active}
                      className={index === active ? "active" : ""}
                      onMouseDown={(event) => event.preventDefault()}
                      onClick={() => go(result)}
                      onMouseEnter={() => setActive(index)}
                    >
                      {result.game
                        ? <ResultArtwork gameId={result.game.id} title={result.title} platform={result.platform} />
                        : <span className="result-icon" aria-hidden="true">{result.group[0]}</span>}
                      <span><b data-l10n="off">{result.title}</b><small data-l10n={result.group === "Files" ? "off" : undefined}>{result.detail}</small></span>
                    </div>
                  );
                })}
              </div>
            ))
          )}
        </div>
        {/* Always mounted, so a screen reader hears each new count instead of a region appearing. */}
        <p className="visually-hidden" role="status" aria-live="polite">{announcement}</p>
        <p className="search-hint" aria-hidden="true">↑↓ to choose · Enter to open · Esc to close</p>
      </section>
    </div>
  );
}

function ResultArtwork({ gameId, title, platform }: { gameId: string; title: string; platform?: string }) {
  const [url, setUrl] = useState<string | null>(null);
  useEffect(() => {
    const controller = new AbortController();
    let objectUrl: string | null = null;
    const coverPlatform = normalizeCoverPlatform(platform);
    setUrl(null);
    apiBlob(`/games/${gameId}/artwork${coverPlatform ? `?platform=${encodeURIComponent(coverPlatform)}` : ""}`, controller.signal).then((blob) => {
      if (controller.signal.aborted || !blob) return;
      objectUrl = URL.createObjectURL(blob);
      setUrl(objectUrl);
    }).catch(() => undefined);
    return () => { controller.abort(); if (objectUrl) URL.revokeObjectURL(objectUrl); };
  }, [gameId, platform]);
  const coverPlatform = normalizeCoverPlatform(platform);
  return (
    <span
      className={`result-cover retail-cover ${url ? "has-artwork" : ""}`}
      data-platform={coverPlatform}
      aria-hidden="true"
    >
      {url ? <img src={url} alt="" /> : title.slice(0, 1).toUpperCase()}
    </span>
  );
}
