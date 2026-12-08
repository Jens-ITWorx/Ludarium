import { useEffect, useMemo, useState } from "react";
import { formatNumber } from "../../i18n/format";
import { api, platformName } from "../../api/client";
import type {
  BrowserPlayCapability,
  Capabilities,
  Game,
  NativeRemotePlayCapability,
  Page,
  PlatformSummary,
  PlayabilitySummary,
} from "../../api/types";
import { capabilitiesUrl, nativePlatforms, nativePlayerFor } from "../../api/nativePlayers";
import { href } from "../../app/routes";
import { Empty, LoadFailure, Loading } from "../../components/Overlay";

type RepairCapability = {
  available: boolean;
  state: string;
  message: string;
  emulator: string;
  automaticRestore: boolean;
};

type PlayabilityRow = {
  game: Game;
  platform: string;
  capability: RepairCapability;
};
type CheatCatalogStatus = { cached: boolean; source: string; version: string; indexedFiles: number; updatedAt: string | null };

// Platforms with no isolated player at all. A platform a player owns answers for itself through its
// own capability route, including when its runtime is not configured, so it does not belong here.
const nativeRoadmap: Record<string, { emulator: string; message: string }> = {
  "3ds": { emulator: "Azahar", message: "The isolated Azahar player is not release-qualified on this server yet." },
  psvita: { emulator: "Vita3K", message: "The isolated Vita3K player is not release-qualified on this server yet." },
  wiiu: { emulator: "Cemu", message: "The isolated Cemu player is not release-qualified on this server yet." },
  "wii-u": { emulator: "Cemu", message: "The isolated Cemu player is not release-qualified on this server yet." },
  xbox: { emulator: "xemu", message: "The isolated xemu player is not release-qualified on this server yet." },
  xbox360: { emulator: "Xenia", message: "Xenia's Linux runtime is not release-qualified; no playable claim is made." },
  "xbox-360": { emulator: "Xenia", message: "Xenia's Linux runtime is not release-qualified; no playable claim is made." },
};

const removableTags = /\s*[\[(](?:usa|europe|eur|japan|jpn|world|en(?:,[a-z]{2})*|rev(?:ision)?\s*\w+|v\d+(?:\.\d+)*|beta|demo|prototype|unl|titleid[^\])]*|[0-9a-f]{16})[\])]/gi;
const fileExtension = /\.(?:nes|sfc|smc|gb|gbc|gba|n64|z64|v64|nds|3ds|cia|cci|pbp|chd|iso|cso|isz|bin|xci|nsp|wbfs|rvz|gcz|wad|wux|wud|rpx|vpk|xiso|zip|7z)$/i;
const switchIdentity = /\s*\[[0-9a-f]{16}]\s*\[v\d+]\s*/gi;

export function suggestDisplayTitle(title: string) {
  let value = title.trim().replace(fileExtension, "").replace(switchIdentity, " ");
  value = value.replace(/^(?:\d{5,}|[0-9a-f]{16})[\s._-]+/i, "").replace(removableTags, " ");
  value = value.replace(/[_]+/g, " ").replace(/\s+-\s+[A-Z0-9]{2,12}$/, "");
  value = value.replace(/\s{2,}/g, " ").replace(/\s+([:;,])/g, "$1").trim();
  if (value && value === value.toUpperCase() && /[A-Z]{4}/.test(value)) {
    value = value.toLocaleLowerCase().replace(/(^|[\s:–—-])\p{L}/gu, (letter) => letter.toLocaleUpperCase());
  }
  return value || title.trim();
}

async function allGames(signal: AbortSignal) {
  const first = await api<Page<Game>>("/games?page=1&pageSize=200", { signal });
  const pages = Math.ceil(first.total / first.pageSize);
  if (pages <= 1) return first.items;
  const rest = await Promise.all(Array.from({ length: pages - 1 }, (_, index) =>
    api<Page<Game>>(`/games?page=${index + 2}&pageSize=200`, { signal })));
  return [first, ...rest].flatMap((page) => page.items);
}

async function gamesForPlatform(platform: string, signal: AbortSignal) {
  const first = await api<Page<Game>>(`/games?platform=${encodeURIComponent(platform)}&page=1&pageSize=200`, { signal });
  const pages = Math.ceil(first.total / first.pageSize);
  if (pages <= 1) return first.items;
  const rest = await Promise.all(Array.from({ length: pages - 1 }, (_, index) =>
    api<Page<Game>>(`/games?platform=${encodeURIComponent(platform)}&page=${index + 2}&pageSize=200`, { signal })));
  return [first, ...rest].flatMap((page) => page.items);
}

async function capabilitiesFor(platform: string, games: Game[], signal: AbortSignal) {
  // A platform served by an isolated sidecar answers on that player's own capability route.
  const player = nativePlayerFor(platform);
  const batches = Array.from({ length: Math.ceil(games.length / 50) }, (_, index) => games.slice(index * 50, index * 50 + 50));
  const responses = await Promise.all(batches.map((batch) => {
    const ids = batch.map((game) => game.id).join(",");
    const url = player ? capabilitiesUrl(player.key, ids) : `/games/play-capabilities?ids=${ids}`;
    return api<(BrowserPlayCapability | NativeRemotePlayCapability)[]>(url, { signal });
  }));
  return new Map(responses.flat().map((capability) => [capability.gameId, capability]));
}

function normalizeCapability(capability: BrowserPlayCapability | NativeRemotePlayCapability): RepairCapability {
  return {
    available: capability.available,
    state: capability.state,
    message: capability.message,
    emulator: capability.emulator || "Player",
    automaticRestore: "automaticRestore" in capability && capability.automaticRestore,
  };
}

export function unavailablePlatformCapability(platform: string): RepairCapability {
  const target = nativeRoadmap[platform.toLocaleLowerCase()];
  return {
    available: false,
    state: "PlayerUnavailable",
    message: target?.message ?? "No release-qualified isolated player is configured for this platform.",
    emulator: target?.emulator ?? "No qualified player",
    automaticRestore: false,
  };
}

export function LibraryRepair() {
  const [rows, setRows] = useState<PlayabilityRow[] | null>(null);
  const [games, setGames] = useState<Game[] | null>(null);
  const [error, setError] = useState("");
  const [reload, setReload] = useState(0);
  const [availability, setAvailability] = useState<"blocked" | "ready" | "all">("blocked");
  const [platform, setPlatform] = useState("all");
  const [issue, setIssue] = useState("all");
  const [search, setSearch] = useState("");
  const [renaming, setRenaming] = useState<string | null>(null);
  const [message, setMessage] = useState("");
  const [cheatStatus, setCheatStatus] = useState<CheatCatalogStatus | null>(null);
  const [playabilitySummary, setPlayabilitySummary] = useState<PlayabilitySummary | null>(null);
  const [refreshingCheats, setRefreshingCheats] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    setRows(null); setGames(null); setError("");
    void Promise.resolve().then(() => api<PlayabilitySummary>("/system/playability", { signal: controller.signal }))
      .then((summary) => { if (!controller.signal.aborted) setPlayabilitySummary(summary); })
      .catch(() => undefined);
    Promise.all([
      api<Capabilities>("/system/capabilities", { signal: controller.signal }),
      api<PlatformSummary[]>("/platforms", { signal: controller.signal }),
      allGames(controller.signal),
      api<CheatCatalogStatus>("/system/cheats", { signal: controller.signal }),
    ]).then(async ([capabilities, summaries, libraryGames, cheats]) => {
      const browserPlatforms = capabilities.browserPlay?.releaseQualified?.map((entry) => entry.platform) ?? [];
      // Every platform a player owns can answer for itself; the rest explain why they cannot.
      const supported = new Set([...browserPlatforms, ...nativePlatforms]);
      const catalogPlatforms = summaries.filter((entry) => entry.games > 0).map((entry) => entry.platform);
      const platformRows = await Promise.all(catalogPlatforms.map(async (platformId) => {
        const platformGames = await gamesForPlatform(platformId, controller.signal);
        if (!platformGames.length) return [];
        if (!supported.has(platformId))
          return platformGames.map((game): PlayabilityRow => ({ game, platform: platformId, capability: unavailablePlatformCapability(platformId) }));
        const byId = await capabilitiesFor(platformId, platformGames, controller.signal);
        return platformGames.flatMap((game): PlayabilityRow[] => {
          const capability = byId.get(game.id);
          return capability ? [{ game, platform: platformId, capability: normalizeCapability(capability) }] : [];
        });
      }));
      if (!controller.signal.aborted) {
        setRows(platformRows.flat().sort((left, right) =>
          Number(left.capability.available) - Number(right.capability.available) ||
          left.platform.localeCompare(right.platform) || left.game.title.localeCompare(right.game.title)));
        setGames(libraryGames);
        setCheatStatus(cheats);
      }
    }).catch((reason) => {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : "Library repair data could not be loaded.");
    });
    return () => controller.abort();
  }, [reload]);

  const platforms = useMemo(() => [...new Set((rows ?? []).map((row) => row.platform))], [rows]);
  const issues = useMemo(() => [...new Set((rows ?? []).filter((row) => !row.capability.available).map((row) => row.capability.state))], [rows]);
  const filtered = useMemo(() => (rows ?? []).filter((row) =>
    (availability === "all" || row.capability.available === (availability === "ready")) &&
    (platform === "all" || row.platform === platform) &&
    (issue === "all" || row.capability.state === issue) &&
    (!search.trim() || row.game.title.toLocaleLowerCase().includes(search.trim().toLocaleLowerCase()))),
  [availability, issue, platform, rows, search]);
  const naming = useMemo(() => (games ?? []).map((game) => ({ game, suggestion: suggestDisplayTitle(game.title) }))
    .filter((entry) => entry.suggestion !== entry.game.title).slice(0, 100), [games]);
  const ready = rows?.filter((row) => row.capability.available).length ?? 0;

  async function applyDisplayName(game: Game, title: string) {
    setRenaming(game.id); setMessage("");
    try {
      const updated = await api<Game>(`/games/${game.id}`, {
        method: "PATCH",
        body: JSON.stringify({ title, expectedVersion: game.version }),
      });
      setGames((current) => current?.map((item) => item.id === updated.id ? updated : item) ?? null);
      setRows((current) => current?.map((row) => row.game.id === updated.id ? { ...row, game: updated } : row) ?? null);
      setMessage(`Display name updated to “${updated.title}”. The source file was not changed.`);
    } catch (reason) {
      setMessage(reason instanceof Error ? reason.message : "The display name could not be updated.");
    } finally { setRenaming(null); }
  }

  async function refreshCheats() {
    setRefreshingCheats(true); setMessage("Refreshing the pinned cheat catalog…");
    try {
      const status = await api<CheatCatalogStatus>("/system/cheats/refresh", { method: "POST" });
      setCheatStatus(status);
      setMessage(`Cheat catalog ready with ${formatNumber(status.indexedFiles)} platform-specific files.`);
    } catch (reason) {
      setMessage(reason instanceof Error ? reason.message : "The cheat catalog could not be refreshed.");
    } finally { setRefreshingCheats(false); }
  }

  return <>
    <div className="section-heading">
      <div><h2>Playability & repair</h2><p>See exactly which games can start and what blocks the others.</p></div>
      <button onClick={() => setReload((value) => value + 1)}>Refresh checks</button>
    </div>
    {error ? <LoadFailure title="Playability could not be checked" text={error} onRetry={() => setReload((value) => value + 1)} /> : !rows ? <>
      {playabilitySummary && <div className="repair-summary" aria-label="Collection playability summary">
        <article><span>Playable copy present</span><b>{formatNumber(playabilitySummary.ready)}</b><small>of {formatNumber(playabilitySummary.supported)} games on supported platforms</small></article>
        <article><span>Source repair needed</span><b>{formatNumber(playabilitySummary.blocked)}</b><small>missing or unsupported linked source copy</small></article>
        <article><span>Outside qualified players</span><b>{formatNumber(playabilitySummary.unsupported)}</b><small>tracked without a playable claim</small></article>
      </div>}
      <Loading />
    </> : <>
      <div className="repair-summary" aria-label="Playability summary">
        <article><span>Ready now</span><b>{ready}</b><small>of {rows.length} catalog entries checked</small></article>
        <article><span>Needs attention</span><b>{rows.length - ready}</b><small>with a concrete repair reason</small></article>
        <article><span>Platforms checked</span><b>{platforms.length}</b><small>browser and isolated players</small></article>
      </div>
      <div className="repair-filters">
        <label className="field"><span>Status</span><select value={availability} onChange={(event) => setAvailability(event.target.value as typeof availability)}><option value="blocked">Needs attention</option><option value="ready">Ready</option><option value="all">All</option></select></label>
        <label className="field"><span>Platform</span><select value={platform} onChange={(event) => setPlatform(event.target.value)}><option value="all">All platforms</option>{platforms.map((id) => <option key={id} value={id}>{platformName(id)}</option>)}</select></label>
        <label className="field"><span>Problem</span><select value={issue} onChange={(event) => setIssue(event.target.value)}><option value="all">All reasons</option>{issues.map((state) => <option key={state}>{state}</option>)}</select></label>
        <label className="field repair-search"><span>Find game</span><input value={search} onChange={(event) => setSearch(event.target.value)} placeholder="Animal Crossing…" /></label>
      </div>
      {/* This workspace opens on the games that need attention. When none do, "No games match these
          filters" reads as a dead end and hides the good news, so the archive says what is true. */}
      {!filtered.length ? (
        availability === "blocked" && rows.length > 0 && rows.length === ready
          ? <Empty title="Every checked game can start"
              text={`All ${ready} platform entries are ready. Switch the status filter to Ready or All to see them.`} />
          : <Empty title="No games match these filters" text="Change a status, platform or problem filter." />
      ) : <div className="repair-list">
        {filtered.map((row) => <article key={`${row.platform}:${row.game.id}`} className={row.capability.available ? "ready" : "blocked"}>
          <i aria-hidden="true" /><span><b>{row.game.title}</b><small>{platformName(row.platform)} · {row.capability.emulator}</small></span>
          <span className="repair-reason"><b>{row.capability.available ? "Ready to play" : row.capability.state.replace(/([a-z])([A-Z])/g, "$1 $2")}</b><small>{row.capability.message}</small></span>
          <span className="repair-data">{row.capability.automaticRestore ? "Automatic restore" : row.capability.available ? "Native/manual saves" : "—"}</span>
          <span className="repair-actions">
            {row.capability.state === "MissingRom" && <a className="button compact secondary" href={href("Settings", "libraries")}>Verify source</a>}
            <a className="button compact" href={href("Library", "games", row.game.id)}>Open game</a>
          </span>
        </article>)}
      </div>}
    </>}

    <div className="section-heading repair-naming-heading">
      <div><h2>Automatic cheats</h2><p>Exact-title codes for the bundled browser emulators, cached locally and never guessed across regions.</p></div>
      <button disabled={refreshingCheats} onClick={() => void refreshCheats()}>{refreshingCheats ? "Refreshing…" : cheatStatus?.cached ? "Refresh catalog" : "Get cheat catalog"}</button>
    </div>
    <div className="source-safety-note"><strong>{cheatStatus?.cached ? `${formatNumber(cheatStatus.indexedFiles)} files indexed` : "Catalog not cached yet"}</strong><span>{cheatStatus?.cached ? `${cheatStatus.source} ${cheatStatus.version}. Matching cheats appear automatically in EmulatorJS’s Cheats menu.` : "The first browser play lookup can fetch the pinned Libretro index automatically, or you can prepare it now."} Cheats remain opt-in inside the player.</span></div>

    <div className="section-heading repair-naming-heading">
      <div><h2>Clean display names</h2><p>Review safer titles without renaming, moving or modifying the read-only source files.</p></div>
    </div>
    <div className="source-safety-note"><strong>Why display names?</strong><span>Source filenames are provenance and remain read-only. Applying a suggestion changes only Ludarium’s catalog title, is audited, and survives rescans as a manual override.</span></div>
    {/* The failure above already offers a retry; a spinner here would wait for data that is not coming. */}
    {error && !games ? <p className="capability-note">Naming suggestions appear once the library can be read again.</p> : !games ? <Loading /> : naming.length === 0 ? <Empty title="Names already look clean" text="No conservative cleanup suggestions were found." /> : <div className="naming-review-list">
      {naming.map(({ game, suggestion }) => <article key={game.id}>
        <span><small>Current</small><s>{game.title}</s></span><span><small>Suggested display name</small><b>{suggestion}</b></span>
        <button disabled={renaming !== null} onClick={() => void applyDisplayName(game, suggestion)}>{renaming === game.id ? "Applying…" : "Use display name"}</button>
      </article>)}
    </div>}
    {message && <p className="notice" role="status">{message}</p>}
  </>;
}
