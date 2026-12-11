import { Suspense, useEffect, useMemo, useRef, useState } from "react";
import { countOf, formatDateTime, formatNumber, uiLocale } from "../../i18n/format";
import { api, apiBlob, apiDownload, apiUpload, bytes, platformName } from "../../api/client";
import type {
  Artifact,
  ArtifactDetails,
  Library,
  ArtworkInfo,
  Claim,
  CollectionRule,
  Game,
  GameAchievementProgress,
  GameArtwork,
  GameGroup,
  GameDataItem,
  GameDataRevision,
  GameMedia,
  GameRelation,
  GameTag,
  GameUserState,
  Page,
  PlatformSummary,
  PlayabilitySummary,
  Release,
  BrowserPlayCapability,
  BrowserPlaySession,
  RemotePlayers,
  NativeRemotePlayCapability,
  NativeRemotePlayerSession,
  TagSummary,
  EmulatorOption,
  EmulatorSettingsOverview,
  EmulatorValues,
  GameEmulatorSettings,
} from "../../api/types";
import type { Route } from "../../app/routes";
import { href, openFileDetails, openGameDetails } from "../../app/routes";
import { Empty, LiveRegion, LoadFailure, Loading, Overlay, Skeleton } from "../../components/Overlay";
import { PlatformVisual, platformPresentation } from "../../components/PlatformVisual";
import { readLibraryDensity, readLibraryLayout, saveLibraryPreference } from "./libraryPreferences";
import { BrowserPlayer, NativeRemotePlayer } from "./players";
import { EmulatorOptionFields } from "../settings/EmulatorSettings";
import {
  describeState, endNativeSession, fetchNativeCapabilities, fetchNativeCapability,
  nativePlayerForReleases, playerStatus, startNativeSession,
} from "../../api/nativePlayers";
import { useConfirm } from "../../components/ConfirmDialog";
import { sharedCollections, sharedRemotePlayers } from "../../api/sharedRequests";
import { ArtworkPreview } from "../../components/ArtworkPreview";
import { normalizeCoverPlatform, selectCoverPlatform } from "../../components/retailCover";
import "./libraryWorkspace.css";
/** A live native player session plus the affordances that session supports. */
type NativeSession = {
  game: Game;
  session: NativeRemotePlayerSession;
  savestates: boolean;
  vaultBacked: boolean;
};
const primaryDetailTabs = ["overview", "library", "data", "releases"];
const secondaryDetailTabs = ["media", "relations", "achievements", "files", "artwork", "provenance"];
const detailTabs = [...primaryDetailTabs, ...secondaryDetailTabs];
const detailTabLabels: Record<string, string> = {
  overview: "Overview",
  library: "My library",
  data: "Saves & states",
  releases: "Releases",
  media: "Media",
  relations: "Relations",
  achievements: "Achievements",
  files: "Files & Integrity",
  artwork: "Artwork",
  provenance: "Provenance",
};
const playStatuses: [string, string][] = [
  ["Backlog", "Backlog"],
  ["Playing", "Playing"],
  ["Paused", "Paused"],
  ["Completed", "Completed"],
  ["Abandoned", "Abandoned"],
];
const sortLabels: Record<string, string> = {
  title: "Title",
  recent: "Recently added",
  played: "Last played",
  rating: "Your rating",
  updated: "Recently updated",
};

function isGameRecord(value: unknown): value is Game {
  if (!value || typeof value !== "object" || Array.isArray(value)) return false;
  const game = value as Partial<Game>;
  return typeof game.id === "string"
    && game.id.length > 0
    && typeof game.title === "string"
    && game.title.trim().length > 0
    && typeof game.version === "number"
    && (game.origin === "Scan" || game.origin === "Manual");
}

const tabs = [
  ["games", "Games", "Games"],
  ["collections", "Collections", "Collections"],
  ["platforms", "Platforms", "Platforms"],
  ["windows", "Windows installers", "Windows"],
  ["files", "Files · Advanced", "Files"],
];
const metadataFields = [
  ["officialTitle", "Official title"],
  ["alternateTitles", "Alternate titles"],
  ["description", "Description"],
  ["releaseDate", "Release date"],
  ["developer", "Developer"],
  ["publisher", "Publisher"],
  ["genre", "Genre"],
  ["players", "Players"],
  ["region", "Region"],
  ["franchise", "Franchise"],
  ["edition", "Edition"],
] as const;
function metadataValue(field: (typeof metadataFields)[number][0], value: string) {
  if (field !== "releaseDate") return value;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : new Intl.DateTimeFormat(uiLocale(), { dateStyle: "long" }).format(date);
}
export function LibraryWorkspace({ route }: { route: Route }) {
  const section = ["games", "collections", "platforms", "windows", "files"].includes(
    route.section,
  )
    ? route.section
    : "games";
  return (
    <>
      <header className={`page-heading ${section === "games" ? "library-games-heading" : ""}`}>
        <div>
          <h1>Library</h1>
          <p>
            Browse your game collection first. Technical file details stay
            available when you need them.
          </p>
        </div>
      </header>
      <nav className="tabs" aria-label="Library views">
        {tabs.map(([id, label, shortLabel]) => (
          <a
            className={section === id ? "active" : ""}
            aria-current={section === id ? "page" : undefined}
            href={href("Library", id)}
            key={id}
          >
            <span className="tab-label-full">{label}</span>
            <span className="tab-label-short">{shortLabel}</span>
          </a>
        ))}
      </nav>
      {section === "games" ? (
        <Games
          // Not keyed on the open game: opening or closing details must not rebuild the shelf, or
          // the card that opened them is gone by the time focus should return to it.
          key={`games:${route.filter ?? "all"}:${route.playable ? "playable" : "any"}`}
          initialId={route.id}
          initialPlatform={route.filter}
          initialPlayable={route.playable}
        />
      ) : section === "collections" ? (
        <Collections selectedId={route.id} />
      ) : section === "platforms" ? (
        <Platforms selected={route.id} />
      ) : section === "windows" ? (
        <Files key="windows" windows initialId={route.id} />
      ) : (
        <Files key="files" initialId={route.id} />
      )}
    </>
  );
}

function Collections({ selectedId }: { selectedId?: string }) {
  const [items, setItems] = useState<GameGroup[] | null>(null);
  const [selected, setSelected] = useState<GameGroup | null>(null);
  const [games, setGames] = useState<Page<Game> | null>(null);
  const [releases, setReleases] = useState<Release[]>([]);
  const [search, setSearch] = useState("");
  const [candidates, setCandidates] = useState<Game[]>([]);
  const [editor, setEditor] = useState<"create" | "edit" | null>(null);
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [gamesError, setGamesError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const editorTrigger = useRef<HTMLElement | null>(null);
  const confirmation = useConfirm();
  const gameLoadGeneration = useRef(0);
  const coverPlatforms = useMemo(() => {
    const byGame = new Map<string, Array<string | null>>();
    for (const release of releases) {
      const platforms = byGame.get(release.gameId) ?? [];
      platforms.push(release.platform);
      byGame.set(release.gameId, platforms);
    }
    const gameIds = games?.items.map((game) => game.id) ?? [...byGame.keys()];
    return new Map(gameIds.map((gameId) => [
      gameId,
      selectCoverPlatform(byGame.get(gameId) ?? [], selected?.rule?.platform),
    ]));
  }, [games?.items, releases, selected?.rule?.platform]);
  const loadGames = async (collection: GameGroup, generation = ++gameLoadGeneration.current) => {
    setGamesError("");
    try {
      const page = await api<Page<Game>>(`/collections/${collection.id}/games?page=1&pageSize=100`);
      const ids = page.items.map((game) => game.id).join(",");
      const visibleReleases = ids ? await api<Release[]>(`/releases?ids=${ids}`).catch(() => []) : [];
      if (gameLoadGeneration.current !== generation) return;
      setReleases(visibleReleases);
      setGames(page);
    } catch (error) {
      if (gameLoadGeneration.current === generation) setGamesError(error instanceof Error ? error.message : "The games in this collection could not be loaded.");
    }
  };
  const load = async (preferredId?: string) => {
    const generation = ++gameLoadGeneration.current;
    setLoadError("");
    let collections: GameGroup[];
    try {
      collections = await api<GameGroup[]>("/collections");
    } catch (error) {
      if (gameLoadGeneration.current === generation) setLoadError(error instanceof Error ? error.message : "Collections could not be loaded.");
      return;
    }
    if (gameLoadGeneration.current !== generation) return;
    const ordered = [...collections].sort((left, right) => Number(right.pinned) - Number(left.pinned) || left.name.localeCompare(right.name));
    setItems(ordered);
    const next = ordered.find((item) => item.id === (preferredId ?? selectedId)) ?? ordered[0] ?? null;
    setSelected(next);
    if (next) await loadGames(next, generation);
    else { setGames(null); setReleases([]); }
  };
  useEffect(() => {
    void load(selectedId);
    return () => { gameLoadGeneration.current += 1; };
  }, [selectedId, reloadVersion]);
  useEffect(() => {
    if (!search.trim() || selected?.kind !== "Static") { setCandidates([]); return; }
    const controller = new AbortController();
    const timer = setTimeout(() => {
      api<Page<Game>>(`/games?q=${encodeURIComponent(search)}&page=1&pageSize=8`, { signal: controller.signal })
        .then((page) => setCandidates(page.items.filter((game) => !games?.items.some((item) => item.id === game.id))))
        .catch(() => setCandidates([]));
    }, 220);
    return () => { clearTimeout(timer); controller.abort(); };
  }, [games?.items, search, selected?.kind]);
  async function openCollection(collection: GameGroup) {
    setSelected(collection);
    setGames(null);
    setReleases([]);
    location.hash = href("Library", "collections", collection.id);
    await loadGames(collection);
  }
  async function saveCollection(input: { name: string; description: string | null; kind: GameGroup["kind"]; rule: CollectionRule | null; pinned: boolean }) {
    setMessage("Saving collection…");
    const saved = selected && editor === "edit"
      ? await api<GameGroup>(`/collections/${selected.id}`, { method: "PUT", body: JSON.stringify({ collection: input, expectedVersion: selected.version }) })
      : await api<GameGroup>("/collections", { method: "POST", body: JSON.stringify(input) });
    setEditor(null);
    setMessage(`${saved.name} saved.`);
    dispatchEvent(new Event("ludarium:collections"));
    await load(saved.id);
    location.hash = href("Library", "collections", saved.id);
  }
  async function removeCollection() {
    if (!selected) return;
    const collection = selected;
    confirmation.confirm({
      title: `Delete “${collection.name}”?`,
      body: <p>The collection itself is removed. The games in it, and every source file, stay exactly as they are.</p>,
      confirmLabel: "Delete collection",
      destructive: true,
      onConfirm: () => deleteCollection(collection),
    });
  }
  async function deleteCollection(selected: GameGroup) {
    await api(`/collections/${selected.id}?expectedVersion=${selected.version}`, { method: "DELETE" });
    setSelected(null);
    dispatchEvent(new Event("ludarium:collections"));
    location.hash = href("Library", "collections");
    await load();
  }
  const openEditor = (mode: "create" | "edit", source: HTMLElement) => {
    editorTrigger.current = source;
    setEditor(mode);
  };
  const editorDialog = editor && <CollectionEditor collection={editor === "edit" ? selected : null} onClose={() => setEditor(null)} onSave={saveCollection} returnFocus={editorTrigger.current} />;
  if (loadError && !items) return <>
    <LoadFailure title="Collections couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
  </>;
  // One empty state for an empty workspace: an empty index beside an empty detail said the same
  // thing twice, with two different calls to action.
  if (items && items.length === 0) return <div className="collections-empty">
    {confirmation.dialog}
    <h2 className="visually-hidden">Collections</h2>
    <Empty
      title="No collections yet"
      text="Collections group games without moving or changing any source file. Create a hand-picked set or a rule-based smart collection."
      action={<button className="primary" onClick={(event) => openEditor("create", event.currentTarget)}>Create collection</button>}
      visual="library"
    />
    <LiveRegion>{message && <p className="notice">{message}</p>}</LiveRegion>
    {editorDialog}
  </div>;
  return <div className="collections-workspace">
    {confirmation.dialog}
    <aside className="collection-index" aria-label="Collection list">
      <div className="section-heading compact-heading"><div><h2>Collections</h2><p>Curated sets and live rules.</p></div><button className="primary compact" onClick={(event) => openEditor("create", event.currentTarget)}>New</button></div>
      {!items ? <Skeleton variant="rows" count={4} label="Loading collections…" /> : items.map((collection) =>
        <button className={selected?.id === collection.id ? "active" : ""} key={collection.id} onClick={() => void openCollection(collection)}>
          <span><b data-l10n="off">{collection.name}</b><small>{`${collectionKindLabels[collection.kind] ?? collection.kind} · ${countOf(collection.gameCount, "game", "games")}`}</small></span>
          {collection.pinned && <em>Pinned</em>}
        </button>)}
    </aside>
    <section className="collection-detail" aria-label="Collection details">
      {!selected ? (!items ? <Skeleton variant="covers" count={6} label="Loading collection…" /> : null) : <>
        <header><div><span className="eyebrow">{`${collectionKindLabels[selected.kind] ?? selected.kind} collection`}</span><h2 data-l10n="off">{selected.name}</h2><p data-l10n={selected.description ? "off" : undefined}>{selected.description || "No description yet."}</p></div><div className="inline-actions"><button onClick={(event) => openEditor("edit", event.currentTarget)}>Edit</button><button className="danger" onClick={() => void removeCollection()}>Delete</button></div></header>
        {selected.kind !== "Static" && <div className="collection-rule-summary"><b>Live rule</b><span>{[
          selected.rule?.query && `title contains “${selected.rule.query}”`, selected.rule?.platform && `platform ${platformName(selected.rule.platform)}`,
          selected.rule?.tags?.length && `tags ${selected.rule.tags.join(", ")}`, selected.rule?.status && `status ${selected.rule.status}`,
          selected.rule?.favorite != null && (selected.rule.favorite ? "favorites" : "not favorites")
        ].filter(Boolean).join(" · ") || "All games"}</span></div>}
        {selected.kind === "Static" && <div className="collection-add"><label className="field"><span>Add a game</span><input value={search} onChange={(event) => setSearch(event.target.value)} placeholder="Search your library" /></label>{candidates.length > 0 && <div className="collection-search-results">{candidates.map((game) => <button key={game.id} onClick={async () => { await api(`/collections/${selected.id}/games`, { method: "POST", body: JSON.stringify({ gameId: game.id }) }); setSearch(""); await load(selected.id); }}><span><b data-l10n="off">{game.title}</b><small>Add to <span data-l10n="off">{selected.name}</span></small></span><strong>+</strong></button>)}</div>}</div>}
        {gamesError && !games ? <LoadFailure title="This collection couldn’t be loaded" text={gamesError} onRetry={() => void loadGames(selected)} /> : !games ? <Skeleton variant="covers" count={6} label="Loading collection…" /> : games.items.length === 0 ? <Empty title="This collection is empty" text={selected.kind === "Static" ? "Search above to add the first game." : "No games currently satisfy this rule."} /> : <div className="collection-game-list">{games.items.map((game) => <article key={game.id}><a href={href("Library", "games", game.id)}><ArtworkPreview gameId={game.id} title={game.title} platform={coverPlatforms.get(game.id)} className="collection-cover" /><span><b data-l10n="off">{game.title}</b><small>Open game details</small></span></a>{selected.kind === "Static" && <button aria-label={`Remove ${game.title} from ${selected.name}`} onClick={async () => { await api(`/collections/${selected.id}/games/${game.id}`, { method: "DELETE" }); await load(selected.id); }}>Remove</button>}</article>)}</div>}
      </>}
      <LiveRegion>{message && <p className="notice">{message}</p>}</LiveRegion>
    </section>
    {editorDialog}
  </div>;
}
const collectionKindLabels: Record<string, string> = { Static: "Hand-picked", Smart: "Smart rule", Virtual: "Virtual view" };

function CollectionEditor({ collection, onClose, onSave, returnFocus }: { collection: GameGroup | null; onClose: () => void; onSave: (input: { name: string; description: string | null; kind: GameGroup["kind"]; rule: CollectionRule | null; pinned: boolean }) => Promise<void>; returnFocus: HTMLElement | null }) {
  const [form, setForm] = useState({ name: collection?.name ?? "", description: collection?.description ?? "", kind: collection?.kind ?? "Static" as GameGroup["kind"], pinned: collection?.pinned ?? false, query: collection?.rule?.query ?? "", platform: collection?.rule?.platform ?? "", tags: collection?.rule?.tags?.join(", ") ?? "", status: collection?.rule?.status ?? "" });
  const [busy, setBusy] = useState(false);
  return <Overlay kind="dialog" title={collection ? "Edit collection" : "New collection"} onClose={onClose} returnFocus={returnFocus}>
    <form className="focused-form" onSubmit={async (event) => { event.preventDefault(); setBusy(true); try { await onSave({ name: form.name, description: form.description || null, kind: form.kind, pinned: form.pinned, rule: form.kind === "Static" ? null : { query: form.query || null, platform: form.platform || null, tags: form.tags.split(",").map((tag) => tag.trim()).filter(Boolean), status: form.status as GameUserState["status"] || null } }); } finally { setBusy(false); } }}>
      <label className="field"><span>Name</span><input autoFocus required value={form.name} onChange={(event) => setForm({ ...form, name: event.target.value })} /></label>
      <label className="field"><span>Description</span><textarea rows={3} value={form.description} onChange={(event) => setForm({ ...form, description: event.target.value })} /></label>
      <label className="field"><span>Collection type</span><select value={form.kind} onChange={(event) => setForm({ ...form, kind: event.target.value as GameGroup["kind"] })}><option value="Static">Hand-picked</option><option value="Smart">Smart rule</option><option value="Virtual">Virtual view</option></select></label>
      {form.kind !== "Static" && <div className="rule-editor"><label className="field"><span>Title contains</span><input value={form.query} onChange={(event) => setForm({ ...form, query: event.target.value })} /></label><label className="field"><span>Platform</span><input value={form.platform} onChange={(event) => setForm({ ...form, platform: event.target.value })} placeholder="snes" aria-describedby="collection-platform-hint" /><small id="collection-platform-hint">Platform id, for example snes or psvita</small></label><label className="field"><span>Tags (comma separated)</span><input value={form.tags} onChange={(event) => setForm({ ...form, tags: event.target.value })} /></label><label className="field"><span>Play status</span><select value={form.status} onChange={(event) => setForm({ ...form, status: event.target.value })}><option value="">Any</option>{["Backlog", "Playing", "Paused", "Completed", "Abandoned"].map((status) => <option key={status}>{status}</option>)}</select></label></div>}
      <label className="choice"><input type="checkbox" checked={form.pinned} onChange={(event) => setForm({ ...form, pinned: event.target.checked })} /><span><b>Pin in Collections</b><small>Keep this set at the top of the Collections workspace.</small></span></label>
      <div className="dialog-actions"><button type="button" onClick={onClose}>Cancel</button><button className="primary" disabled={busy}>{busy ? "Saving…" : "Save collection"}</button></div>
    </form>
  </Overlay>;
}
function Games({
  initialId,
  initialPlatform,
  initialPlayable = false,
}: {
  initialPlayable?: boolean;
  initialId?: string;
  initialPlatform?: string;
}) {
  const [data, setData] = useState<Page<Game> | null>(null);
  const [releases, setReleases] = useState<Release[]>([]);
  const [platforms, setPlatforms] = useState<PlatformSummary[]>([]);
  const [catalogTotal, setCatalogTotal] = useState<number | null>(null);
  const [playabilitySummary, setPlayabilitySummary] = useState<PlayabilitySummary | null>(null);
  const [playCapabilities, setPlayCapabilities] = useState<Map<string, BrowserPlayCapability>>(new Map());
  // One map for every native player: a game belongs to at most one of them.
  const [nativeCapabilities, setNativeCapabilities] = useState<Map<string, NativeRemotePlayCapability>>(new Map());
  const [launchingId, setLaunchingId] = useState<string | null>(null);
  const [launchedSession, setLaunchedSession] = useState<BrowserPlaySession | null>(null);
  const [nativeSession, setNativeSession] = useState<NativeSession | null>(null);
  const nativeSessionRef = useRef<NativeSession | null>(null);
  const [launchMessage, setLaunchMessage] = useState("");
  const [searchInput, setSearchInput] = useState("");
  const [query, setQuery] = useState("");
  const [platform, setPlatform] = useState(initialPlatform || "all");
  const [sort, setSort] = useState("title");
  const [favorite, setFavorite] = useState(false);
  const [playStatus, setPlayStatus] = useState("all");
  const [collectionId, setCollectionId] = useState("all");
  const [tag, setTag] = useState("all");
  const [minimumRating, setMinimumRating] = useState("0");
  const [playableOnly, setPlayableOnly] = useState(initialPlayable);
  const [collections, setCollections] = useState<GameGroup[]>([]);
  const [tags, setTags] = useState<TagSummary[]>([]);
  // Tagging, collecting and setting a status could only ever be done one game at a time.
  const [selection, setSelection] = useState<Set<string>>(new Set());
  // A touch screen has no hover to reveal the selection boxes, so selecting is a mode there.
  const [selecting, setSelecting] = useState(false);
  const [bulkBusy, setBulkBusy] = useState("");
  const [bulkMessage, setBulkMessage] = useState("");
  const [bulkTag, setBulkTag] = useState("");
  const [layout, setLayout] = useState(readLibraryLayout);
  const [density, setDensity] = useState(readLibraryDensity);
  const [filtersOpen, setFiltersOpen] = useState(false);
  const filterTrigger = useRef<HTMLButtonElement>(null);
  // The phone filter panel closes on Escape like every other transient surface, and hands focus back.
  useEffect(() => {
    if (!filtersOpen) return;
    const close = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented) return;
      setFiltersOpen(false);
      filterTrigger.current?.focus();
    };
    addEventListener("keydown", close);
    return () => removeEventListener("keydown", close);
  }, [filtersOpen]);
  const [page, setPage] = useState(1);
  const [loadingGames, setLoadingGames] = useState(true);
  const [loadError, setLoadError] = useState("");
  const [capabilityWarning, setCapabilityWarning] = useState("");
  const [checkingPlay, setCheckingPlay] = useState(true);
  const [reloadVersion, setReloadVersion] = useState(0);
  const [artworkStatus, setArtworkStatus] = useState("");
  const [enriching, setEnriching] = useState(false);
  const [selected, setSelected] = useState<Game | null>(null);
  const [deepLinkState, setDeepLinkState] = useState<"idle" | "loading" | "error">(initialId ? "loading" : "idle");
  const [deepLinkMessage, setDeepLinkMessage] = useState("");
  const [create, setCreate] = useState(false);
  const trigger = useRef<HTMLElement | null>(null);
  const shelfScroll = useRef<number | null>(null);
  useEffect(() => { nativeSessionRef.current = nativeSession; }, [nativeSession]);
  // Leaving the workspace revokes the capability, which now also stops the running title.
  useEffect(() => () => {
    const active = nativeSessionRef.current;
    if (active) void endNativeSession(active.session.player, active.session.id).catch(() => undefined);
  }, []);
  useEffect(() => {
    if (!initialId) {
      setSelected(null);
      setDeepLinkState("idle");
      setDeepLinkMessage("");
      if (shelfScroll.current !== null) {
        const top = shelfScroll.current;
        const frame = requestAnimationFrame(() => {
          window.scrollTo({ top, behavior: "instant" });
          shelfScroll.current = null;
        });
        return () => cancelAnimationFrame(frame);
      }
      return;
    }
    const controller = new AbortController();
    // A card opened these details only if it is that game's card; a search result or a deep link
    // has no trigger on this page, and focus then returns to the game's card or the heading.
    if (trigger.current?.closest("[data-game-id]")?.getAttribute("data-game-id") !== initialId) trigger.current = null;
    setDeepLinkState("loading");
    setDeepLinkMessage("");
    api<unknown>(`/games/${initialId}`, { signal: controller.signal })
      .then((game) => {
        if (controller.signal.aborted) return;
        if (!isGameRecord(game)) throw new Error("The catalog returned an invalid game record.");
        setSelected(game);
        setDeepLinkState("idle");
      })
      .catch((error) => {
        if (controller.signal.aborted) return;
        setSelected(null);
        setDeepLinkState("error");
        setDeepLinkMessage(error instanceof Error ? error.message : "The requested game is unavailable.");
      });
    return () => controller.abort();
  }, [initialId]);
  // Filtering and ordering are the catalog's answer, not this page's. Sorting the forty-eight
  // games already on screen reordered a page rather than the library.
  const gamesQuery = () => {
    const params = new URLSearchParams({ page: String(page), pageSize: "48", sort });
    if (query) params.set("q", query);
    if (platform !== "all") params.set("platform", platform);
    if (favorite) params.set("favorite", "true");
    if (playStatus !== "all") params.set("status", playStatus);
    if (collectionId !== "all") params.set("collectionId", collectionId);
    if (tag !== "all") params.set("tag", tag);
    if (minimumRating !== "0") params.set("minimumRating", minimumRating);
    if (playableOnly) params.set("playable", "true");
    return params;
  };
  const load = async (signal?: AbortSignal) => {
    setLoadingGames(true);
    setData(null);
    setLoadError("");
    setCapabilityWarning("");
    setCheckingPlay(true);
    try {
      const g = await api<Page<Game>>(`/games?${gamesQuery()}`, { signal });
      if (signal?.aborted) return;
      // Render the catalog page as soon as its bounded query returns. Release metadata and player
      // probes enhance those cards progressively and must never hold the whole shelf blank.
      setData(g);
      setLoadingGames(false);
      setPlayCapabilities(new Map());
      setNativeCapabilities(new Map());
      // Releases are fetched for the games on screen only. Loading the whole catalog on every
      // search, page and filter change was the single largest request the library made.
      const ids = g.items.map((item) => item.id).join(",");
      const platformsRequest = api<PlatformSummary[]>("/platforms", { signal });
      const [releaseResult, platformResult] = await Promise.allSettled([
        ids ? api<Release[]>(`/releases?ids=${ids}`, { signal }) : Promise.resolve([]),
        platformsRequest,
      ]);
      if (signal?.aborted) return;
      const r = releaseResult.status === "fulfilled" ? releaseResult.value : [];
      setReleases(r);
      if (platformResult.status === "fulfilled") setPlatforms(platformResult.value);
      if (releaseResult.status === "rejected" || platformResult.status === "rejected")
        setCapabilityWarning("Some platform or release details are still unavailable. The catalog remains browseable and play actions stay safely hidden until their exact source is verified.");
      if (g.items.length) {
        const ids = g.items.map((item) => item.id).join(",");
        // Only ask a native player about the games that could possibly belong to it.
        const keys = [...new Set(g.items
          .map((game) => nativePlayerForReleases(
            r.filter((release) => release.gameId === game.id).map((release) => release.platform))?.key)
          .filter((key) => key !== undefined))];
        const [browserResult, ...nativeResults] = await Promise.allSettled([
          api<BrowserPlayCapability[]>(`/games/play-capabilities?ids=${ids}`, { signal }),
          ...keys.map((key) => fetchNativeCapabilities(key, ids, { signal })),
        ]);
        if (signal?.aborted) return;
        if (browserResult.status === "fulfilled") {
          setPlayCapabilities(new Map(browserResult.value.map((capability) => [capability.gameId, capability])));
        }
        const native = new Map<string, NativeRemotePlayCapability>();
        for (const result of nativeResults)
          if (result.status === "fulfilled")
            for (const capability of result.value) native.set(capability.gameId, capability);
        setNativeCapabilities(native);
        if (browserResult.status === "rejected" || nativeResults.some((result) => result.status === "rejected")) {
          setCapabilityWarning("Play readiness could not be checked for every game. Games remain browseable and unavailable play actions stay safely hidden.");
        }
      }
    } catch (error) {
      if (signal?.aborted) return;
      setLoadError(error instanceof Error ? error.message : "The library could not be loaded.");
    } finally {
      if (!signal?.aborted) {
        setLoadingGames(false);
        setCheckingPlay(false);
      }
    }
  };
  useEffect(() => {
    const timer = window.setTimeout(() => {
      setQuery(searchInput.trim());
      setPage(1);
    }, 280);
    return () => window.clearTimeout(timer);
  }, [searchInput]);
  useEffect(() => {
    const controller = new AbortController();
    setReleases([]);
    void load(controller.signal);
    return () => controller.abort();
  }, [query, page, platform, sort, favorite, playStatus, collectionId, tag, minimumRating, playableOnly, reloadVersion]);
  // Collections and tags only populate the filter controls, so they are fetched once. The catalog
  // total comes with them: the rail used to add up the per-platform counts, which counts a game
  // released on two platforms twice and leaves out a game that has no platform at all, so the rail
  // and the result summary disagreed on the same screen about how many games there are.
  useEffect(() => {
    const controller = new AbortController();
    void Promise.allSettled([
      sharedCollections(),
      api<TagSummary[]>("/tags", { signal: controller.signal }),
      api<Page<Game>>("/games?page=1&pageSize=1", { signal: controller.signal }),
      Promise.resolve().then(() => api<PlayabilitySummary>("/system/playability", { signal: controller.signal })),
    ]).then(([collectionResult, tagResult, catalogResult, playabilityResult]) => {
      if (controller.signal.aborted) return;
      if (collectionResult.status === "fulfilled") setCollections(collectionResult.value);
      if (tagResult.status === "fulfilled") setTags(tagResult.value);
      if (catalogResult.status === "fulfilled") setCatalogTotal(catalogResult.value.total);
      if (playabilityResult.status === "fulfilled" && typeof playabilityResult.value.ready === "number" && typeof playabilityResult.value.supported === "number")
        setPlayabilitySummary(playabilityResult.value);
    });
    return () => controller.abort();
  }, [reloadVersion]);
  const games = data?.items ?? [];
  const selectedGames = games.filter((game) => selection.has(game.id));
  function toggleSelected(id: string) {
    setBulkMessage("");
    setSelection((current) => {
      const next = new Set(current);
      if (!next.delete(id)) next.add(id);
      return next;
    });
  }
  /**
   * Applies one change to every selected game.
   *
   * Each game keeps its own optimistic-concurrency version, so the work is per game rather than one
   * blind write, and a game that has changed underneath is reported instead of overwritten.
   */
  async function applyToSelection(label: string, apply: (game: Game) => Promise<void>) {
    if (!selectedGames.length) return;
    setBulkBusy(label);
    setBulkMessage("");
    const failures: string[] = [];
    for (const game of selectedGames) {
      try { await apply(game); }
      catch { failures.push(game.title); }
    }
    setBulkBusy("");
    setBulkMessage(failures.length
      ? `${label} applied to ${selectedGames.length - failures.length} of ${selectedGames.length}. Unchanged: ${failures.slice(0, 3).join(", ")}${failures.length > 3 ? "…" : ""}.`
      : `${label} applied to ${selectedGames.length} ${selectedGames.length === 1 ? "game" : "games"}.`);
    if (failures.length < selectedGames.length) {
      setSelection(new Set());
      setReloadVersion((value) => value + 1);
    }
  }
  const setSelectionState = (label: string, change: (state: GameUserState) => Partial<GameUserState>) =>
    applyToSelection(label, async (game) => {
      const state = await api<GameUserState>(`/games/${game.id}/state`);
      await api(`/games/${game.id}/state`, {
        method: "PUT",
        body: JSON.stringify({
          state: {
            favorite: state.favorite, status: state.status, rating: state.rating,
            difficulty: state.difficulty, completionPercent: state.completionPercent,
            notes: state.notes, playCount: state.playCount, lastPlayedAt: state.lastPlayedAt,
            ...change(state),
          },
          expectedVersion: state.version,
        }),
      });
    });
  const filtersActive = Boolean(query) || platform !== "all" || favorite || playableOnly ||
    playStatus !== "all" || minimumRating !== "0" || collectionId !== "all" || tag !== "all" ||
    sort !== "title";
  function resetFilters() {
    setSearchInput("");
    setQuery("");
    setPlatform("all");
    setSort("title");
    setFavorite(false);
    setPlayableOnly(false);
    setPlayStatus("all");
    setMinimumRating("0");
    setCollectionId("all");
    setTag("all");
    setPage(1);
    setFiltersOpen(false);
    location.hash = href("Library", "games");
  }
  const releasesByGame = useMemo(() => {
    const grouped = new Map<string, Release[]>();
    for (const release of releases) {
      const current = grouped.get(release.gameId);
      if (current) current.push(release);
      else grouped.set(release.gameId, [release]);
    }
    return grouped;
  }, [releases]);
  const pagePlayableCount = games.filter((game) =>
    Boolean(playCapabilities.get(game.id)?.available || nativeCapabilities.get(game.id)?.available)).length;
  async function createGame(title: string) {
    const game = await api<Game>("/games", {
      method: "POST",
      body: JSON.stringify({ title }),
    });
    setCreate(false);
    await load();
    setSelected(game);
  }
  async function enrichArtwork() {
    setEnriching(true);
    setArtworkStatus("Finding verified cover artwork…");
    try {
      await api("/games/artwork/enrich", { method: "POST" });
      setArtworkStatus("Artwork enrichment was queued. Follow durable progress in Activity.");
    } catch (error) {
      setArtworkStatus(error instanceof Error ? error.message : "Cover artwork could not be refreshed.");
    } finally {
      setEnriching(false);
    }
  }
  async function launchBrowserGame(game: Game, source: HTMLElement) {
    setLaunchingId(game.id);
    setLaunchMessage("");
    trigger.current = source;
    try {
      const session = await api<BrowserPlaySession>(`/games/${game.id}/play-sessions`, { method: "POST" });
      setLaunchedSession(session);
      setSelected(game);
    } catch (error) {
      setLaunchMessage(error instanceof Error ? error.message : "The play session could not be started.");
      setSelected(game);
    } finally {
      setLaunchingId(null);
    }
  }
  /**
   * The details drawer passes what it already resolved for the game. A game opened by link or from Home
   * is usually not on the shelf behind the drawer, so the shelf's releases and capabilities miss it.
   */
  async function launchNativeGame(game: Game, source: HTMLElement, known?: NativeLaunchContext) {
    const capability = known?.capability ?? nativeCapabilities.get(game.id);
    const player = known?.player ?? nativePlayerForReleases((releasesByGame.get(game.id) ?? []).map((release) => release.platform));
    const key = capability?.player ?? player?.key;
    if (!key) {
      setLaunchMessage("Ludarium could not resolve an isolated player for this game.");
      setSelected(game);
      return;
    }
    setLaunchingId(game.id);
    setLaunchMessage("");
    trigger.current = source;
    try {
      const session = await startNativeSession(key, game.id);
      setNativeSession({
        game,
        session,
        savestates: capability?.supportsSavestates ?? false,
        vaultBacked: capability?.automaticRestore ?? false,
      });
    } catch (error) {
      setLaunchMessage(error instanceof Error ? error.message
        : `The embedded ${capability?.emulator ?? player?.emulator ?? "remote"} player could not be started.`);
      setSelected(game);
    } finally {
      setLaunchingId(null);
    }
  }
  async function exitNativePlayer() {
    if (!nativeSession) return;
    await endNativeSession(nativeSession.session.player, nativeSession.session.id).catch(() => undefined);
    setNativeSession(null);
    trigger.current?.focus();
  }
  /** Where focus goes when the drawer closes and its trigger is gone: the game's card, else the heading. */
  function restoreFocusAfterDetails(gameId: string) {
    const card = document.querySelector<HTMLElement>(`.game-tile[data-game-id="${CSS.escape(gameId)}"] .game-card`);
    if (card) { card.focus(); return; }
    const heading = document.querySelector<HTMLElement>("#content h1, main h1");
    if (heading) {
      if (!heading.hasAttribute("tabindex")) heading.tabIndex = -1;
      heading.focus();
    }
  }
  function closeGameDetails() {
    setSelected(null);
    setLaunchedSession(null);
    setLaunchMessage("");
    if (history.state?.ludariumOverlay === "game" && history.state?.ludariumOverlayFrom) {
      history.back();
      return;
    }
    const shelf = new URLSearchParams({ view: "games" });
    if (initialPlatform) shelf.set("platform", initialPlatform);
    if (initialPlayable) shelf.set("playable", "true");
    location.hash = `#Library?${shelf}`;
  }
  return (
    <>
      {platforms.length > 0 && (
        <nav className="library-platform-rail" aria-label="Browse games by platform">
          <a className={platform === "all" ? "active" : ""} aria-current={platform === "all" ? "page" : undefined} href={href("Library", "games")}>
            <span className="platform-rail-all">ALL</span>
            <span><b>All games</b>{catalogTotal !== null && <small>{countOf(catalogTotal, "title", "titles")}</small>}</span>
          </a>
          {platforms.map((item) => (
            <a className={platform === item.platform ? "active" : ""} aria-current={platform === item.platform ? "page" : undefined} href={`${href("Library", "games")}&platform=${encodeURIComponent(item.platform)}`} key={item.platform}>
              <PlatformVisual platform={item.platform} compact />
              <span><b>{platformName(item.platform)}</b><small>{formatNumber(item.games)} games</small></span>
            </a>
          ))}
          <a className="platform-rail-overview" href={href("Library", "platforms")}>
            <span aria-hidden="true">＋</span><span><b>Platform overview</b><small>Storage and coverage</small></span>
          </a>
        </nav>
      )}
      {platform !== "all" && (() => {
        // A platform's shelf opens with the hardware it belongs to, as a game library app does.
        const summary = platforms.find((item) => item.platform === platform);
        return <section className="platform-hero" aria-label={`${platformName(platform)} in your library`}>
          <PlatformVisual platform={platform} compact />
          <div>
            <h2>{platformName(platform)}</h2>
            {summary && <p>{`${formatNumber(summary.games)} ${summary.games === 1 ? "game" : "games"} · ${bytes(summary.bytes)} on disk`}</p>}
          </div>
        </section>;
      })()}
      <button ref={filterTrigger} className="mobile-filter-trigger secondary" aria-expanded={filtersOpen} aria-controls="library-filters" onClick={() => setFiltersOpen((value) => !value)}>
        {filtersOpen ? "Close filters" : "Filters & view"}
      </button>
      <div id="library-filters" className={`collection-toolbar ${filtersOpen ? "mobile-open" : ""}`} aria-label="Library filters and actions">
        <label className="field search-field">
          <span>Search games</span>
          <input
            value={searchInput}
            onChange={(e) => {
              setSearchInput(e.target.value);
            }}
            placeholder="Title or stored version"
            autoComplete="off"
          />
        </label>
        <label className="field">
          <span>Platform</span>
          <select
            value={platform}
            onChange={(e) => {
              const value = e.target.value;
              setPlatform(value);
              setPage(1);
              setFiltersOpen(false);
              location.hash =
                value === "all"
                  ? href("Library", "games")
                  : `${href("Library", "games")}&platform=${encodeURIComponent(value)}`;
            }}
          >
            <option value="all">All platforms</option>
            {platforms.map((p) => (
              <option value={p.platform} key={p.platform}>
                {platformName(p.platform)}
              </option>
            ))}
          </select>
        </label>
        <label className="field">
          <span>Sort</span>
          <select value={sort} onChange={(e) => { setSort(e.target.value); setPage(1); }}>
            <option value="title">Title</option>
            <option value="recent">Recently added</option>
            <option value="played">Last played</option>
            <option value="rating">Your rating</option>
            <option value="updated">Recently updated</option>
          </select>
        </label>
        <label className="field">
          <span>Play status</span>
          <select value={playStatus} onChange={(e) => { setPlayStatus(e.target.value); setPage(1); }}>
            <option value="all">Any status</option>
            {playStatuses.map(([value, label]) => <option value={value} key={value}>{label}</option>)}
          </select>
        </label>
        <label className="field">
          <span>Rating</span>
          <select value={minimumRating} onChange={(e) => { setMinimumRating(e.target.value); setPage(1); }}>
            <option value="0">Any rating</option>
            {[5, 4, 3, 2, 1].map((value) => <option value={String(value)} key={value}>{`${value}★ and up`}</option>)}
          </select>
        </label>
        {collections.length > 0 && <label className="field">
          <span>Collection</span>
          <select value={collectionId} onChange={(e) => { setCollectionId(e.target.value); setPage(1); }}>
            <option value="all">Any collection</option>
            {collections.map((item) => <option data-l10n="off" value={item.id} key={item.id}>{item.name}</option>)}
          </select>
        </label>}
        {tags.length > 0 && <label className="field">
          <span>Tag</span>
          <select value={tag} onChange={(e) => { setTag(e.target.value); setPage(1); }}>
            <option value="all">Any tag</option>
            {tags.map((item) => <option data-l10n="off" value={item.normalizedName} key={item.normalizedName}>{item.name} ({item.gameCount})</option>)}
          </select>
        </label>}
        <div className="library-toggles" role="group" aria-label="Quick filters">
          <button className={favorite ? "active" : ""} aria-pressed={favorite}
            onClick={() => { setFavorite((value) => !value); setPage(1); }}>Favourites</button>
          <button className={playableOnly ? "active" : ""} aria-pressed={playableOnly}
            onClick={() => { setPlayableOnly((value) => !value); setPage(1); }}>Playable copy</button>
        </div>
        <div className="view-toggle" aria-label="View">
          <button
            className={layout === "grid" ? "active" : ""}
            onClick={() => { setLayout("grid"); saveLibraryPreference(localStorage, "layout", "grid"); }}
          >
            Grid
          </button>
          <button
            className={layout === "list" ? "active" : ""}
            onClick={() => { setLayout("list"); saveLibraryPreference(localStorage, "layout", "list"); }}
          >
            List
          </button>
        </div>
        <div className="view-toggle density-toggle" aria-label="Card density">
          {(["comfortable", "compact"] as const).map((value) => (
            <button key={value} className={density === value ? "active" : ""} aria-pressed={density === value} onClick={() => { setDensity(value); saveLibraryPreference(localStorage, "density", value); }}>
              {value === "comfortable" ? "Roomy" : "Compact"}
            </button>
          ))}
        </div>
        <details className="library-actions">
          <summary className="button secondary">Library actions</summary>
          <div>
            <button disabled={enriching} onClick={() => void enrichArtwork()}>{enriching ? "Finding covers…" : "Find covers"}</button>
            <button onClick={(e) => { trigger.current = e.currentTarget; setCreate(true); }}>Add game</button>
            <button aria-pressed={selecting} onClick={() => {
              if (selecting) { setSelection(new Set()); setBulkMessage(""); }
              setSelecting(!selecting);
            }}>{selecting ? "Stop selecting" : "Select games"}</button>
          </div>
        </details>
      </div>
      {filtersActive && (
        <div className="filter-chips" aria-label="Active filters">
          {query && <button onClick={() => { setSearchInput(""); setQuery(""); setPage(1); }}><span>Search:</span> <span data-l10n="off">{query}</span> <span aria-hidden="true">×</span></button>}
          {platform !== "all" && <button onClick={() => { setPlatform("all"); setPage(1); location.hash = href("Library", "games"); }}>{platformName(platform)} <span aria-hidden="true">×</span></button>}
          {favorite && <button onClick={() => { setFavorite(false); setPage(1); }}>Favourites <span aria-hidden="true">×</span></button>}
          {playableOnly && <button onClick={() => { setPlayableOnly(false); setPage(1); }}>Playable copy <span aria-hidden="true">×</span></button>}
          {playStatus !== "all" && <button onClick={() => { setPlayStatus("all"); setPage(1); }}>{playStatuses.find(([value]) => value === playStatus)?.[1]} <span aria-hidden="true">×</span></button>}
          {minimumRating !== "0" && <button onClick={() => { setMinimumRating("0"); setPage(1); }}>{minimumRating}★ and up <span aria-hidden="true">×</span></button>}
          {collectionId !== "all" && <button onClick={() => { setCollectionId("all"); setPage(1); }}><span data-l10n="off">{collections.find((item) => item.id === collectionId)?.name ?? "Collection"}</span> <span aria-hidden="true">×</span></button>}
          {tag !== "all" && <button onClick={() => { setTag("all"); setPage(1); }}><span data-l10n="off">{tags.find((item) => item.normalizedName === tag)?.name ?? tag}</span> <span aria-hidden="true">×</span></button>}
          {sort !== "title" && <button onClick={() => setSort("title")}>{sortLabels[sort] ?? sort} <span aria-hidden="true">×</span></button>}
          <button className="reset" onClick={resetFilters}>Reset filters</button>
        </div>
      )}
      {selectedGames.length > 0 && (
        <div className="bulk-bar" role="group" aria-label={`${selectedGames.length} selected games`}>
          <strong>{selectedGames.length} selected</strong>
          <button disabled={!!bulkBusy} onClick={() => void setSelectionState("Favourite", () => ({ favorite: true }))}>
            {bulkBusy === "Favourite" ? "Working…" : "Favourite"}
          </button>
          <button disabled={!!bulkBusy} onClick={() => void setSelectionState("Remove favourite", () => ({ favorite: false }))}>
            {bulkBusy === "Remove favourite" ? "Working…" : "Unfavourite"}
          </button>
          <label className="field compact-field">
            <span>Set status</span>
            <select value="" disabled={!!bulkBusy} onChange={(event) => {
              const value = event.target.value;
              event.target.value = "";
              if (value) void setSelectionState(`Status ${playStatuses.find(([id]) => id === value)?.[1]}`, () => ({ status: value as GameUserState["status"] }));
            }}>
              <option value="">Choose…</option>
              {playStatuses.map(([value, label]) => <option value={value} key={value}>{label}</option>)}
            </select>
          </label>
          {collections.length > 0 && <label className="field compact-field">
            <span>Add to collection</span>
            <select value="" disabled={!!bulkBusy} onChange={(event) => {
              const value = event.target.value;
              event.target.value = "";
              const collection = collections.find((item) => item.id === value);
              if (collection) void applyToSelection(`Added to ${collection.name}`, (game) =>
                api(`/collections/${collection.id}/games`, { method: "POST", body: JSON.stringify({ gameId: game.id }) }));
            }}>
              <option value="">Choose…</option>
              {collections.filter((item) => item.kind === "Static").map((item) => <option data-l10n="off" value={item.id} key={item.id}>{item.name}</option>)}
            </select>
          </label>}
          <form className="bulk-tag" onSubmit={(event) => {
            event.preventDefault();
            const name = bulkTag.trim();
            if (!name) return;
            void applyToSelection(`Tag ${name}`, (game) =>
              api(`/games/${game.id}/tags`, { method: "POST", body: JSON.stringify({ name }) }));
            setBulkTag("");
          }}>
            <label className="field compact-field">
              <span>Add tag</span>
              <input value={bulkTag} onChange={(event) => setBulkTag(event.target.value)}
                placeholder="Co-op, Backlog…" maxLength={60} />
            </label>
            <button className="secondary compact" disabled={!!bulkBusy || !bulkTag.trim()}>Add</button>
          </form>
          <button className="reset" disabled={!!bulkBusy} onClick={() => { setSelection(new Set()); setBulkMessage(""); }}>
            Clear selection
          </button>
        </div>
      )}
      <LiveRegion>
        {bulkMessage && <p className="artwork-sync-status">{bulkMessage}</p>}
        {artworkStatus && <p className="artwork-sync-status">{artworkStatus}</p>}
      </LiveRegion>
      {deepLinkState === "loading" && <div className="library-load-notice" role="status"><span><strong>Opening game details…</strong> Loading the exact catalog record.</span></div>}
      {deepLinkState === "error" && <div className="library-load-notice error" role="alert"><span><strong>Game details could not be opened.</strong> {deepLinkMessage}</span><a className="button secondary compact" href={href("Library", "games")}>Return to Library</a></div>}
      {capabilityWarning && <div className="library-load-notice" role="status"><span><strong>Play status is temporarily incomplete.</strong> {capabilityWarning}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Check again</button></div>}
      <LiveRegion className="visually-hidden" message={loadingGames ? "" : data ? (data.total ? `${countOf(data.total, "game", "games")} found` : "No games match") : ""} />
      {data && !loadingGames && data.total > 0 && (
        <div className="library-results-summary">
          <span>
            <strong>{formatNumber(data.total)}</strong>{" "}
            {data.total === 1 ? "game" : "games"}
            {platform !== "all" ? ` on ${platformName(platform)}` : filtersActive ? " match your filters" : " across all platforms"}
          </span>
          <small className="library-results-page">{`Page ${page} of ${Math.max(1, Math.ceil(data.total / data.pageSize))}`}</small>
          <div className="library-results-readiness">
            {playabilitySummary && <span className="library-coverage">
              {playabilitySummary.supported > 0 && <meter aria-hidden="true" min={0} max={playabilitySummary.supported} value={playabilitySummary.ready} />}
              <span>{`${formatNumber(playabilitySummary.ready)} of ${formatNumber(playabilitySummary.supported)} supported games have a playable copy`}</span>
            </span>}
            <span>{checkingPlay ? "Checking play readiness…" : capabilityWarning ? "Play readiness is incomplete" : `${formatNumber(pagePlayableCount)} ready to play on this page`}</span>
          </div>
        </div>
      )}
      {loadingGames ? (
        <Skeleton variant="covers" count={layout === "list" ? 6 : 12} label="Loading games…" />
      ) : loadError && !data ? (
        <LoadFailure title="The library is temporarily unavailable" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : !data ? (
        <Skeleton variant="covers" count={12} label="Loading games…" />
      ) : !data.total ? (
        <Empty
          title={filtersActive ? "No games match these filters" : "No games yet"}
          text={filtersActive ? "Clear the active filters to return to your complete library." : "Run a scan to identify games, or add one manually."}
          action={
            <button className="primary" onClick={filtersActive ? resetFilters : () => setCreate(true)}>
              {filtersActive ? "Clear filters" : "Add a game"}
            </button>
          }
          visual="library"
        />
      ) : !games.length ? (
        <Empty
          title="No games match these filters"
          text="Choose another platform or clear the search to see the collection."
        />
      ) : (
        <div className={`game-browser ${layout} density-${density} ${selecting || selection.size > 0 ? "is-selecting" : ""}`}>
          {games.map((game) => <GameTile
            key={game.id}
            game={game}
            releases={releasesByGame.get(game.id) ?? []}
            coverPlatform={platform !== "all" ? platform : undefined}
            capability={playCapabilities.get(game.id)}
            nativeCapability={nativeCapabilities.get(game.id)}
            selected={selection.has(game.id)}
            onToggleSelected={() => toggleSelected(game.id)}
            launching={launchingId === game.id}
            onOpen={(source) => {
              trigger.current = source;
              shelfScroll.current = window.scrollY;
              setLaunchedSession(null);
              setLaunchMessage("");
              setSelected(game);
              openGameDetails(game.id, platform, initialPlayable);
            }}
            onBrowserPlay={(source) => void launchBrowserGame(game, source)}
            onNativePlay={(source) => void launchNativeGame(game, source)}
          />)}
        </div>
      )}
      {data && data.total > data.pageSize && (
        <Pager data={data} page={page} setPage={setPage} />
      )}{" "}
      {selected && !nativeSession && (
        <GameDrawer
          game={selected}
          selectedPlatform={platform !== "all" ? platform : undefined}
          initialPlaySession={launchedSession?.gameId === selected.id ? launchedSession : null}
          initialPlayMessage={launchMessage}
          nativeLaunching={launchingId === selected.id}
          onNativePlay={(source, known) => void launchNativeGame(selected, source, known)}
          onClose={closeGameDetails}
          onDeleted={async () => {
            setSelected(null);
            await load();
            location.hash = href("Library", "games");
          }}
          returnFocus={trigger.current}
          onFocusLost={() => restoreFocusAfterDetails(selected.id)}
        />
      )}{" "}
      {nativeSession && <Suspense fallback={<Loading />}><NativeRemotePlayer
        game={nativeSession.game}
        session={nativeSession.session}
        savestates={nativeSession.savestates}
        vaultBacked={nativeSession.vaultBacked}
        onExit={() => void exitNativePlayer()}
      /></Suspense>}{" "}
      {create && (
        <CreateGame
          onClose={() => setCreate(false)}
          onCreate={createGame}
          returnFocus={trigger.current}
        />
      )}
    </>
  );
}
type NativeLaunchContext = {
  player?: ReturnType<typeof nativePlayerForReleases>;
  capability?: NativeRemotePlayCapability;
};

function GameTile({ game, releases, coverPlatform, capability, nativeCapability, launching, selected, onOpen, onBrowserPlay, onNativePlay, onToggleSelected }: {
  game: Game;
  releases: Release[];
  coverPlatform?: string;
  capability?: BrowserPlayCapability;
  nativeCapability?: NativeRemotePlayCapability;
  launching: boolean;
  selected: boolean;
  onOpen: (source: HTMLElement) => void;
  onBrowserPlay: (source: HTMLElement) => void;
  onNativePlay: (source: HTMLElement) => void;
  onToggleSelected: () => void;
}) {
  const platformIds = [...new Set(releases.map((release) => release.platform).filter((value): value is string => Boolean(value)))];
  const platforms = platformIds.map(platformName);
  const nativePlayer = nativePlayerForReleases(platformIds);
  const nativePlayable = Boolean(nativePlayer && nativeCapability?.available);
  const browserPlayable = Boolean(capability?.available);
  const playable = browserPlayable || nativePlayable;
  return <article className={`game-tile ${playable ? "is-playable" : ""} ${selected ? "is-selected" : ""}`} data-game-id={game.id}>
    <label className="game-select" title={`Select ${game.title}`}>
      <input type="checkbox" checked={selected} onChange={onToggleSelected} />
      <span className="visually-hidden">{`Select ${game.title}`}</span>
    </label>
    <button className="game-card" aria-label={`View details for ${game.title}`} onClick={(event) => onOpen(event.currentTarget)}>
      <Cover gameId={game.id} title={game.title} platform={selectCoverPlatform(platformIds, coverPlatform)} />
      <span className="game-card-copy">
        <b data-l10n="off">{game.title}</b>
        <small>{platforms.length ? platforms.join(" · ") : "Platform not identified"}</small>
        <em>{`${releases.length} stored ${releases.length === 1 ? "version" : "versions"}`}</em>
      </span>
    </button>
    {playable && <div className="game-card-play">
      {browserPlayable ? <button className="quick-play" disabled={launching} aria-label={`Play ${game.title} in browser`} onClick={(event) => onBrowserPlay(event.currentTarget)}>
        <span aria-hidden="true">▶</span>{launching ? "Starting…" : "Play"}
      </button> : <button className="quick-play" disabled={launching} onClick={(event) => onNativePlay(event.currentTarget)} aria-label={`Play ${game.title} in Ludarium's ${nativePlayer?.emulator ?? "remote"} player`}>
        <span aria-hidden="true">▶</span>{launching ? "Connecting…" : "Play"}
      </button>}
      <span className="play-ready"><i aria-hidden="true" />{browserPlayable ? "Browser ready" : `${nativePlayer?.emulator ?? "Remote"} ready`}</span>
    </div>}
    {nativePlayer && !playable && nativeCapability && <div className="game-card-play unavailable" title={nativeCapability.message}>
      <span className="play-ready"><i aria-hidden="true" />{describeState(nativeCapability.state)}</span>
    </div>}
  </article>;
}

function Cover({ gameId, title, platform, candidateId }: { gameId: string; title: string; platform?: string; candidateId?: string }) {
  const hue = [...title].reduce((n, c) => n + c.charCodeAt(0), 0) % 360;
  const monogram = title.split(/\s+/).filter(Boolean).slice(0, 3).map((part) => part[0]).join("").toLocaleUpperCase();
  const coverPlatform = normalizeCoverPlatform(platform);
  const [artwork, setArtwork] = useState<string | null>(null);
  const [artworkLoading, setArtworkLoading] = useState(false);
  const [artworkAttempted, setArtworkAttempted] = useState(false);
  const [visible, setVisible] = useState(false);
  const coverRef = useRef<HTMLSpanElement>(null);
  useEffect(() => {
    const element = coverRef.current;
    if (!element || typeof IntersectionObserver === "undefined") {
      setVisible(true);
      return;
    }
    const observer = new IntersectionObserver(
      ([entry]) => {
        if (entry.isIntersecting) {
          setVisible(true);
          observer.disconnect();
        }
      },
      { rootMargin: "320px" },
    );
    observer.observe(element);
    return () => observer.disconnect();
  }, []);
  useEffect(() => {
    if (!visible) return;
    setArtwork(null);
    setArtworkLoading(true);
    setArtworkAttempted(false);
    const controller = new AbortController();
    let url: string | null = null;
    const parameters = new URLSearchParams();
    if (candidateId) parameters.set("candidate", candidateId);
    else if (coverPlatform) parameters.set("platform", coverPlatform);
    apiBlob(`/games/${gameId}/artwork${parameters.size ? `?${parameters}` : ""}`, controller.signal)
      .then((blob) => {
        if (!blob || controller.signal.aborted) return;
        url = URL.createObjectURL(blob);
        setArtwork(url);
      })
      .catch(() => {
        // Artwork is optional; navigation can cancel an in-flight lookup.
      }).finally(() => {
        if (!controller.signal.aborted) {
          setArtworkLoading(false);
          setArtworkAttempted(true);
        }
      });
    return () => {
      controller.abort();
      if (url) URL.revokeObjectURL(url);
    };
  }, [candidateId, coverPlatform, gameId, visible]);
  return (
    <span
      ref={coverRef}
      className={`cover ${!visible || artworkLoading || (!artwork && !artworkAttempted) ? "cover-loading" : artwork ? "has-artwork" : "generated-artwork"}`}
      data-platform={coverPlatform}
      style={{ "--cover-hue": hue } as React.CSSProperties}
    >
      {artwork && <span className="cover-art-backdrop" aria-hidden="true" style={{ backgroundImage: `url(${artwork})` }} />}
      {artwork && <img src={artwork} alt="" onError={() => setArtwork((current) => current === artwork ? null : current)} />}
      {!artwork && artworkAttempted && <span className="cover-placeholder" aria-hidden="true">
        <i><b>{monogram || "L"}</b></i>
        <span><small>{coverPlatform ? platformName(coverPlatform) : "Archive record"}</small><strong data-l10n="off">{title}</strong></span>
      </span>}
    </span>
  );
}
function ReleaseEditor({ release, game, onCancel, onSave }: {
  release: Release | null; game: Game; onCancel: () => void;
  onSave: (value: { title: string; platform: string | null; region: string | null; revision: string | null }) => Promise<void>;
}) {
  const [form, setForm] = useState({ title: release?.title ?? game.title, platform: release?.platform ?? "", region: release?.region ?? "", revision: release?.revision ?? "" });
  const [busy, setBusy] = useState(false);
  return <form className="focused-form" onSubmit={async (event) => {
    event.preventDefault(); setBusy(true);
    try { await onSave({ title: form.title.trim(), platform: form.platform.trim() || null, region: form.region.trim() || null, revision: form.revision.trim() || null }); }
    finally { setBusy(false); }
  }}>
    <p>{release ? "Only manually added releases can be changed. Every change is version-checked and audited." : "Add a version you manage in Ludarium. Scanned releases remain evidence-bound and read-only."}</p>
    <label className="field"><span>Release title</span><input required autoFocus value={form.title} onChange={(event) => setForm({ ...form, title: event.target.value })} /></label>
    <label className="field"><span>Platform id</span><input value={form.platform} onChange={(event) => setForm({ ...form, platform: event.target.value })} placeholder="nes" /></label>
    <label className="field"><span>Region</span><input value={form.region} onChange={(event) => setForm({ ...form, region: event.target.value })} placeholder="World" /></label>
    <label className="field"><span>Revision</span><input value={form.revision} onChange={(event) => setForm({ ...form, revision: event.target.value })} placeholder="Rev 1" /></label>
    <div className="dialog-actions"><button type="button" onClick={onCancel}>Cancel</button><button className="primary" disabled={busy}>{busy ? "Saving…" : "Save release"}</button></div>
  </form>;
}

function GameDrawer({
  game,
  selectedPlatform,
  initialPlaySession,
  initialPlayMessage,
  nativeLaunching,
  onNativePlay,
  onClose,
  onDeleted,
  returnFocus,
  onFocusLost,
}: {
  game: Game;
  selectedPlatform?: string;
  initialPlaySession?: BrowserPlaySession | null;
  initialPlayMessage?: string;
  nativeLaunching: boolean;
  onNativePlay: (source: HTMLElement, known: NativeLaunchContext) => void;
  onClose: () => void;
  onDeleted: () => Promise<void>;
  returnFocus: HTMLElement | null;
  onFocusLost?: () => void;
}) {
  const confirmation = useConfirm();
  const [releases, setReleases] = useState<Release[]>([]);
  const [claims, setClaims] = useState<Claim[]>([]);
  const [artworkInfo, setArtworkInfo] = useState<ArtworkInfo | null>(null);
  const [artworkCandidates, setArtworkCandidates] = useState<GameArtwork[]>([]);
  const [tags, setTags] = useState<GameTag[]>([]);
  const [userState, setUserState] = useState<GameUserState | null>(null);
  const [collections, setCollections] = useState<GameGroup[]>([]);
  const [relations, setRelations] = useState<GameRelation[]>([]);
  const [media, setMedia] = useState<GameMedia[]>([]);
  const [achievements, setAchievements] = useState<GameAchievementProgress | null>(null);
  const [gameData, setGameData] = useState<GameDataItem[]>([]);
  const [playCapability, setPlayCapability] = useState<BrowserPlayCapability | null>(null);
  const [nativeCapability, setNativeCapability] = useState<NativeRemotePlayCapability | null>(null);
  const [remotePlayers, setRemotePlayers] = useState<RemotePlayers | null>(null);
  const [playSession, setPlaySession] = useState<BrowserPlaySession | null>(initialPlaySession ?? null);
  const [playMessage, setPlayMessage] = useState(initialPlayMessage ?? "");
  // A native launch fails in the workspace while this drawer is already open; without this its
  // reason never reached the screen and the Play button seemed to do nothing.
  useEffect(() => { if (initialPlayMessage) setPlayMessage(initialPlayMessage); }, [initialPlayMessage]);
  const [playStarting, setPlayStarting] = useState(false);
  const [artworkVersion, setArtworkVersion] = useState(0);
  const [artworkMessage, setArtworkMessage] = useState("");
  const [detailsLoading, setDetailsLoading] = useState(true);
  const [detailFailures, setDetailFailures] = useState(0);
  const [artworkFailures, setArtworkFailures] = useState(0);
  const [releasesLoadedFor, setReleasesLoadedFor] = useState<string | null>(null);
  const [detailReloadVersion, setDetailReloadVersion] = useState(0);
  const [detailTab, setDetailTab] = useState("overview");
  const detailTabRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  function selectDetailTab(tab: string) {
    setDetailTab(tab);
    if (secondaryDetailTabs.includes(tab)) setAdvancedTabsOpen(true);
    setTimeout(() => detailTabRefs.current[tab]?.focus(), 0);
  }
  function moveDetailTab(event: React.KeyboardEvent) {
    const available = advancedTabsOpen ? detailTabs : primaryDetailTabs;
    const current = available.indexOf(detailTab);
    if (current < 0) return;
    const next = event.key === "ArrowRight" ? (current + 1) % available.length
      : event.key === "ArrowLeft" ? (current - 1 + available.length) % available.length
      : event.key === "Home" ? 0
      : event.key === "End" ? available.length - 1
      : -1;
    if (next < 0) return;
    event.preventDefault();
    selectDetailTab(available[next]);
  }
  const [advancedTabsOpen, setAdvancedTabsOpen] = useState(false);
  const [editingMetadata, setEditingMetadata] = useState(false);
  const [metadataDraft, setMetadataDraft] = useState<Record<string, string>>({});
  const [metadataMessage, setMetadataMessage] = useState("");
  const [releaseEditor, setReleaseEditor] = useState<Release | "new" | null>(null);
  const [releaseMessage, setReleaseMessage] = useState("");
  const [wishlistMessage, setWishlistMessage] = useState("");
  const [deletingGame, setDeletingGame] = useState(false);
  const [deleteMessage, setDeleteMessage] = useState("");
  const artworkInput = useRef<HTMLInputElement>(null);
  const artworkPlatform = selectCoverPlatform(releases.map((release) => release.platform), selectedPlatform);
  // Artwork is chosen per platform, and the platform comes from the releases. Waiting for them
  // means the artwork is asked for once, with its platform, instead of once without and once with —
  // which used to send every other detail request twice as well.
  const artworkReady = selectedPlatform !== undefined || releasesLoadedFor === game.id;
  useEffect(() => {
    const controller = new AbortController();
    setDetailsLoading(true);
    setDetailFailures(0);
    setReleasesLoadedFor(null);
    const guarded = <T,>(request: Promise<T>, apply: (value: T) => void) => request.then((value) => {
      if (!controller.signal.aborted) apply(value);
    });
    void Promise.allSettled([
      guarded(api<Release[]>(`/releases?gameId=${game.id}`, { signal: controller.signal }), setReleases)
        .finally(() => { if (!controller.signal.aborted) setReleasesLoadedFor(game.id); }),
      guarded(api<Claim[]>(`/games/${game.id}/claims`, { signal: controller.signal }), setClaims),
      guarded(api<GameTag[]>(`/games/${game.id}/tags`, { signal: controller.signal }), setTags),
      guarded(api<GameUserState>(`/games/${game.id}/state`, { signal: controller.signal }), setUserState),
      // Shared for the session: neither list depends on the game being shown.
      guarded(sharedCollections(), setCollections),
      guarded(api<GameRelation[]>(`/games/${game.id}/relations`, { signal: controller.signal }), setRelations),
      guarded(api<GameMedia[]>(`/games/${game.id}/media`, { signal: controller.signal }), setMedia),
      guarded(api<GameAchievementProgress | undefined>(`/games/${game.id}/achievements`, { signal: controller.signal }), (value) => setAchievements(value ?? null)),
      guarded(api<GameDataItem[]>(`/games/${game.id}/data`, { signal: controller.signal }), setGameData),
      guarded(api<BrowserPlayCapability>(`/games/${game.id}/play-capability`, { signal: controller.signal }), setPlayCapability),
      guarded(sharedRemotePlayers(), setRemotePlayers),
    ]).then((results) => {
      if (controller.signal.aborted) return;
      setDetailFailures(results.filter((result) => result.status === "rejected").length);
      setDetailsLoading(false);
    });
    return () => controller.abort();
  }, [game.id, detailReloadVersion]);
  useEffect(() => {
    if (!artworkReady) return;
    const controller = new AbortController();
    const query = artworkPlatform ? `?platform=${encodeURIComponent(artworkPlatform)}` : "";
    setArtworkFailures(0);
    void Promise.allSettled([
      api<ArtworkInfo>(`/games/${game.id}/artwork-info${query}`, { signal: controller.signal })
        .then((value) => { if (!controller.signal.aborted) setArtworkInfo(value); }),
      api<GameArtwork[]>(`/games/${game.id}/artwork-candidates${query}`, { signal: controller.signal })
        .then((value) => { if (!controller.signal.aborted) setArtworkCandidates(value); }),
    ]).then((results) => {
      if (!controller.signal.aborted) setArtworkFailures(results.filter((result) => result.status === "rejected").length);
    });
    return () => controller.abort();
  }, [artworkReady, artworkPlatform, game.id, detailReloadVersion]);
  // The owning player follows from the releases, so the capability is asked for once they are known.
  useEffect(() => {
    const player = nativePlayerForReleases(releases.map((release) => release.platform));
    if (!player) { setNativeCapability(null); return; }
    const controller = new AbortController();
    fetchNativeCapability(player.key, game.id, { signal: controller.signal })
      .then((capability) => { if (!controller.signal.aborted) setNativeCapability(capability); })
      .catch(() => { if (!controller.signal.aborted) setNativeCapability(null); });
    return () => controller.abort();
  }, [game.id, releases]);
  const failedSections = detailFailures + artworkFailures;
  const metadata = new Map<string, Claim>();
  for (const claim of [...claims].sort((a, b) => Number(b.manualLock) - Number(a.manualLock) || b.createdAt.localeCompare(a.createdAt)))
    if (!metadata.has(claim.field)) metadata.set(claim.field, claim);
  const conflicts = metadataFields.filter(([field]) => {
    const values = new Set(claims.filter((claim) => claim.field === field).map((claim) => claim.value.trim().toLocaleLowerCase()));
    return values.size > 1;
  });
  const nativePlayer = nativePlayerForReleases(releases.map((release) => release.platform));
  const nativeReady = Boolean(nativePlayer && nativeCapability?.available);
  const playReady = Boolean(playCapability?.available || nativeReady);
  // Why a blocked game cannot start, in words, as the panel's heading rather than a label squeezed
  // in beside the "Why can't this start?" action.
  const fileMissing = releases.length > 0 && !playReady && (nativePlayer ? nativeCapability?.state : playCapability?.state) === "MissingRom";
  const blockedReason = playReady ? "" : describeState(nativePlayer ? nativeCapability?.state : playCapability?.state);
  function beginMetadataEdit() {
    setMetadataDraft(Object.fromEntries(metadataFields.map(([field]) => [field, metadata.get(field)?.value ?? ""])));
    setMetadataMessage("");
    setEditingMetadata(true);
  }
  async function saveMetadata(event: React.FormEvent) {
    event.preventDefault();
    const changed = metadataFields.filter(([field]) => {
      const value = metadataDraft[field]?.trim() ?? "";
      return value && value !== (metadata.get(field)?.value ?? "");
    });
    if (!changed.length) {
      setEditingMetadata(false);
      return;
    }
    setMetadataMessage("Saving locked metadata…");
    try {
      const saved = await Promise.all(changed.map(([field]) => api<Claim>(`/games/${game.id}/metadata/${field}`, {
        method: "PUT",
        body: JSON.stringify({ value: metadataDraft[field].trim() }),
      })));
      setClaims((current) => [...current, ...saved]);
      setEditingMetadata(false);
      setMetadataMessage(`${saved.length} manual ${saved.length === 1 ? "field" : "fields"} saved and locked.`);
    } catch (error) {
      setMetadataMessage(error instanceof Error ? error.message : "Metadata could not be saved.");
    }
  }
  async function addToWishlist() {
    setWishlistMessage("Saving…");
    try {
      await api("/wishlist", {
        method: "POST",
        body: JSON.stringify({
          gameId: game.id,
          title: game.title,
          platform: releases[0]?.platform ?? null,
          priority: "Normal",
          notes: null,
          status: "Acquired",
          desiredPrice: null,
          currentPrice: null,
          currency: "EUR",
          storeName: null,
          storeUrl: null,
          edition: null,
          region: null,
          releaseDate: null,
          externalProvider: null,
          externalId: null,
          artworkUrl: null,
        }),
      });
      setWishlistMessage("Saved to your wishlist.");
    } catch (error) {
      setWishlistMessage(error instanceof Error && error.message.toLowerCase().includes("already") ? "Already on your wishlist." : error instanceof Error ? error.message : "Could not save this game.");
    }
  }
  async function startBrowserPlay() {
    setPlayStarting(true);
    setPlayMessage("Starting an isolated play session…");
    try {
      const session = await api<BrowserPlaySession>(`/games/${game.id}/play-sessions`, { method: "POST" });
      setPlaySession(session);
      setPlayMessage("");
    } catch (error) {
      setPlayMessage(error instanceof Error ? error.message : "Browser play could not be started.");
      setPlayCapability(await api<BrowserPlayCapability>(`/games/${game.id}/play-capability`).catch(() => playCapability));
    } finally {
      setPlayStarting(false);
    }
  }
  async function exitBrowserPlay() {
    if (!playSession) return;
    await api(`/play-sessions/${playSession.id}`, { method: "DELETE" }).catch(() => undefined);
    setPlaySession(null);
    setPlayMessage("Play session ended.");
  }
  async function deleteGame() {
    confirmation.confirm({
      title: `Delete “${game.title}”?`,
      body: <>
        <p>This removes the manually created game and everything Ludarium owns for it: releases, metadata, artwork, media, saves and savestates.</p>
        <p>A linked wishlist entry is kept as a standalone item. No source file is touched, and this cannot be undone.</p>
      </>,
      confirmLabel: "Delete game",
      destructive: true,
      onConfirm: removeGame,
    });
  }
  async function removeGame() {
    setDeletingGame(true);
    setDeleteMessage("Deleting the game and its app-owned data…");
    try {
      await api(`/games/${game.id}?expectedVersion=${game.version}`, { method: "DELETE" });
      await onDeleted();
    } catch (error) {
      setDeleteMessage(error instanceof Error ? error.message : "The game could not be deleted.");
      setDeletingGame(false);
    }
  }
  return (
    <Overlay title={game.title} localizeTitle={false} onClose={onClose} returnFocus={returnFocus} onFocusLost={onFocusLost}>
      {confirmation.dialog}
      {playSession && <Suspense fallback={<Loading />}><BrowserPlayer game={game} session={playSession} onExit={() => void exitBrowserPlay()} /></Suspense>}
      <div className="detail-lead">
        <Cover
          key={artworkVersion}
          gameId={game.id}
          title={game.title}
          platform={
            artworkPlatform
          }
        />
        <div>
          <span className="status-pill good">In your archive</span>
          <h3 data-l10n="off">{game.title}</h3>
          {detailsLoading ? <div className="detail-summary-skeleton" role="status" aria-label="Loading game details"><i /><i /></div> : <p>{`${releases.length} stored ${releases.length === 1 ? "version" : "versions"} across ${[...new Set(releases.map((r) => platformName(r.platform)))].join(", ") || "an unidentified platform"}.`}</p>}
          {!detailsLoading && <section className={`play-panel ${playReady ? "ready" : "unavailable"}`} aria-label="Play options">
            <div className="play-panel-copy">
              <span className="play-panel-kicker"><i aria-hidden="true" />{playReady ? "Ready to play" : "Play status"}</span>
              <strong>{nativeReady
                ? `Open with ${(nativePlayer && playerStatus(remotePlayers, nativePlayer.key)?.emulator) ?? nativeCapability?.emulator ?? nativePlayer?.emulator}`
                : playCapability?.available ? `Play with ${playCapability.emulator}` : blockedReason || "No playable copy available"}</strong>
              <small>{nativeReady
                ? nativeCapability?.message
                : playCapability?.available
                  ? `${platformName(playCapability.platform)} · ${playCapability.core} · read-only source streaming`
                  : nativePlayer ? nativeCapability?.message
                    : playCapability?.message ?? "Ludarium could not match this game to a qualified player."}</small>
            </div>
            <div className="play-panel-action">
              {playCapability?.available && !playSession && <button className="primary play-button" disabled={playStarting} onClick={() => void startBrowserPlay()}>
                <span aria-hidden="true">▶</span>{playStarting ? "Starting…" : "Play now"}
              </button>}
              {nativeReady && <button className="primary play-button" disabled={nativeLaunching} onClick={(event) => onNativePlay(event.currentTarget, { player: nativePlayer, capability: nativeCapability ?? undefined })}><span aria-hidden="true">▶</span>{nativeLaunching ? "Connecting…" : `Play in ${nativePlayer?.emulator}`}</button>}
              {/* The workspace that explains and repairs this was only reachable from Settings. */}
              {!playReady && !detailsLoading && <a className="button secondary compact" href={href("Settings", "repair")}>
                Why can’t this start?
              </a>}
            </div>
            {playCapability?.available && <small className="play-panel-footnote">{playCapability.automaticRestore
              ? "Compatible saves and savestates restore automatically."
              : "Vault downloads remain available; automatic restore is not qualified for this core."}</small>}
            {nativeReady && <small className="play-panel-footnote">{nativeCapability?.supportsSavestates
              ? `Native saves and ${nativePlayer?.emulator} savestates persist in app-owned storage.`
              : "Native in-game saves persist in app-owned storage."}{nativeCapability?.automaticRestore
              ? " Captures are stored as immutable vault revisions you can restore."
              : ""}</small>}
            <LiveRegion>{playMessage && <small className="play-panel-message">{playMessage}</small>}</LiveRegion>
          </section>}
          {!detailsLoading && <div className="archive-proof-strip" aria-label="Archive evidence summary">
            <span><small>Added by</small><b>{game.origin === "Scan" ? "Library scan" : "You"}</b></span>
            <span><small>Versions</small><b>{fileMissing ? `${countOf(releases.length, "version", "versions")} · file missing` : countOf(releases.length, "stored copy", "stored copies")}</b></span>
            <span><small>Platform</small><b>{releases[0]?.platform ? platformName(releases[0].platform) : "Not identified yet"}</b></span>
            <span className={playReady ? "ready" : "blocked"}><small>Playback</small><b>{playReady ? "Ready" : "Not available"}</b></span>
          </div>}
          <div className="artwork-actions">
            <span className="artwork-source">
              {detailsLoading ? "Checking artwork source…" : `Artwork: ${artworkInfo?.source === "Uploaded" ? "your uploaded cover" : artworkInfo?.source === "Library" ? "found in the library" : artworkInfo?.source === "Libretro" ? "matched from Libretro box art" : artworkInfo?.source === "Nintendo" ? "matched from the official Nintendo catalog" : artworkInfo?.source === "Steam" ? "matched from Steam library art" : artworkInfo?.source === "SteamDigital" ? "official artwork for a digital-only release" : artworkInfo?.source === "PSXDataCenter" ? "matched by PlayStation serial to an archival front scan" : artworkInfo?.source === "WorldOfGames" ? "matched to a physical retailer front" : artworkInfo?.source === "LaunchBox" ? "matched from the LaunchBox Games Database" : "placeholder — verified cover still needed"}`}
            </span>
            <input
              ref={artworkInput}
              type="file"
              accept="image/jpeg,image/png,image/webp"
              hidden
              onChange={async (event) => {
                const file = event.target.files?.[0];
                if (!file) return;
                setArtworkMessage("Uploading artwork…");
                try {
                  const artworkQuery = artworkPlatform ? `?platform=${encodeURIComponent(artworkPlatform)}` : "";
                  await apiUpload(`/games/${game.id}/artwork${artworkQuery}`, file);
                  const info = await api<ArtworkInfo>(`/games/${game.id}/artwork-info${artworkQuery}`);
                  setArtworkInfo(info);
                  setArtworkCandidates(await api<GameArtwork[]>(`/games/${game.id}/artwork-candidates${artworkQuery}`));
                  setArtworkVersion((value) => value + 1);
                  setArtworkMessage("Artwork updated.");
                } catch (error) {
                  setArtworkMessage(error instanceof Error ? error.message : "Artwork could not be uploaded.");
                } finally {
                  event.target.value = "";
                }
              }}
            />
            <button className="secondary compact" onClick={() => artworkInput.current?.click()}>
              {artworkInfo?.source === "Uploaded" ? "Replace cover" : "Upload cover"}
            </button>
            <button className="secondary compact wishlist-quick-add" onClick={() => void addToWishlist()} aria-label={`Add ${game.title} to wishlist`}>
              <span aria-hidden="true">♥</span> Add to wishlist
            </button>
            {game.origin === "Manual" && <button className="danger compact" disabled={deletingGame} onClick={() => void deleteGame()}>
              {deletingGame ? "Deleting…" : "Delete game"}
            </button>}
            <LiveRegion>
              {artworkMessage && <small>{artworkMessage}</small>}
              {wishlistMessage && <small>{wishlistMessage}</small>}
              {deleteMessage && <small>{deleteMessage}</small>}
            </LiveRegion>
          </div>
        </div>
      </div>
      {failedSections > 0 && <div className="detail-load-notice" role="status"><span><strong>Some details couldn’t be loaded.</strong> The available information remains usable; {failedSections} {failedSections === 1 ? "section is" : "sections are"} temporarily unavailable.</span><button className="secondary compact" onClick={() => setDetailReloadVersion((value) => value + 1)}>Retry details</button></div>}
      {/* One tablist with one selected tab. Two tablists sharing a selection left the primary group
          with nothing selected whenever an advanced tab was open, which is not a valid tab set. */}
      <div className="detail-tab-bar">
        <div className="tabs detail-tabs" role="tablist" aria-label="Game details" onKeyDown={moveDetailTab}>
          {primaryDetailTabs.map((tab) => (
            <button key={tab} role="tab" id={`detail-tab-${tab}`} aria-controls="detail-tab-panel"
              aria-selected={detailTab === tab} tabIndex={detailTab === tab ? 0 : -1}
              ref={(element) => { detailTabRefs.current[tab] = element; }}
              className={detailTab === tab ? "active" : ""} onClick={() => selectDetailTab(tab)}>
              {detailTabLabels[tab]}
            </button>
          ))}
          <div role="presentation" className={`detail-tabs-secondary ${advancedTabsOpen ? "open" : ""}`}>
            {secondaryDetailTabs.map((tab) => (
              <button key={tab} role="tab" id={`detail-tab-${tab}`} aria-controls="detail-tab-panel"
                aria-selected={detailTab === tab} tabIndex={detailTab === tab ? 0 : -1}
                ref={(element) => { detailTabRefs.current[tab] = element; }}
                className={detailTab === tab ? "active" : ""} onClick={() => selectDetailTab(tab)}>
                {detailTabLabels[tab]}
              </button>
            ))}
          </div>
        </div>
        <button className="secondary compact detail-more-toggle" aria-expanded={advancedTabsOpen}
          onClick={() => {
            // Collapsing must never leave the selected tab hidden and the tablist with nothing shown.
            if (advancedTabsOpen && secondaryDetailTabs.includes(detailTab)) setDetailTab("overview");
            setAdvancedTabsOpen((value) => !value);
          }}>
          {advancedTabsOpen ? "Fewer details" : "More details"}
        </button>
      </div>
      <div id="detail-tab-panel" role="tabpanel" tabIndex={0} aria-labelledby={`detail-tab-${detailTab}`}>
      {detailTab === "overview" && <DetailSection title="About this game">
        <div className="section-actions">
          {!editingMetadata && <button className="secondary compact" onClick={beginMetadataEdit}>Edit metadata</button>}
          {conflicts.length > 0 && <span className="status-pill warn">{conflicts.length} {conflicts.length === 1 ? "conflict" : "conflicts"}</span>}
        </div>
        {editingMetadata ? <form className="metadata-editor" onSubmit={(event) => void saveMetadata(event)}>
          <p>Values saved here become manual, auditable locks. Provider refreshes can add alternatives but cannot silently replace them.</p>
          {metadataFields.map(([field, label]) => <label className="field" key={field}>
            <span>{label}</span>
            {field === "description"
              ? <textarea rows={5} value={metadataDraft[field] ?? ""} onChange={(event) => setMetadataDraft((draft) => ({ ...draft, [field]: event.target.value }))} />
              : <input type={field === "releaseDate" ? "date" : "text"} value={metadataDraft[field] ?? ""} onChange={(event) => setMetadataDraft((draft) => ({ ...draft, [field]: event.target.value }))} />}
          </label>)}
          <div className="dialog-actions"><button type="button" onClick={() => setEditingMetadata(false)}>Cancel</button><button className="primary" type="submit">Save changes</button></div>
        </form> : metadataFields.map(([field, label]) => metadata.get(field) ? (
          <div className={field === "description" ? "detail-row detail-description" : "detail-row"} key={field}><span><b>{label}</b><small>{metadataValue(field, metadata.get(field)!.value)}</small></span>{metadata.get(field)!.manualLock && <em>Manual lock</em>}</div>
        ) : null)}
        {!editingMetadata && !claims.some((claim) => claim.field !== "title") && <p>Rich metadata has not been cached yet. File and release information remains fully available offline.</p>}
        {metadataMessage && <p className="inline-status" role="status">{metadataMessage}</p>}
      </DetailSection>}
      {detailTab === "library" && userState && <LibraryStatePanel game={game} state={userState} setState={setUserState} tags={tags} setTags={setTags} collections={collections} />}
      {detailTab === "data" && <GameDataPanel game={game} items={gameData} setItems={setGameData} />}
      {detailTab === "data" && <GameEmulatorPanel gameId={game.id} />}
      {detailTab === "releases" && <DetailSection title="Releases and versions">
        <div className="section-actions">
          {!releaseEditor && <button className="secondary compact" onClick={() => { setReleaseMessage(""); setReleaseEditor("new"); }}>Add release</button>}
        </div>
        {releaseEditor && <ReleaseEditor release={releaseEditor === "new" ? null : releaseEditor} game={game} onCancel={() => setReleaseEditor(null)} onSave={async (value) => {
          try {
            if (releaseEditor === "new") {
              const created = await api<Release>("/releases", { method: "POST", body: JSON.stringify({ gameId: game.id, ...value }) });
              setReleases((items) => [...items, created]); setReleaseMessage("Manual release added and audited.");
            } else {
              const updated = await api<Release>(`/releases/${releaseEditor.id}`, { method: "PUT", body: JSON.stringify({ ...value, expectedVersion: releaseEditor.version }) });
              setReleases((items) => items.map((item) => item.id === updated.id ? updated : item)); setReleaseMessage("Manual release updated and audited.");
            }
            setReleaseEditor(null);
          } catch (error) { setReleaseMessage(error instanceof Error ? error.message : "Release could not be saved."); }
        }} />}
        {releases.length ? (
          releases.map((r) => (
            <div className="detail-row" key={r.id}>
              <span>
                <b data-l10n="off">{r.title}</b>
                <small>
                  {[platformName(r.platform), r.region, r.revision]
                    .filter(Boolean)
                    .join(" · ")}
                </small>
              </span>
              <em>{r.origin === "Manual" ? "Manual" : "Scan evidence"}</em>
              {r.origin === "Manual" && !releaseEditor && <span className="row-actions"><button className="secondary compact" onClick={() => { setReleaseMessage(""); setReleaseEditor(r); }}>Edit</button><button className="danger compact" onClick={() => confirmation.confirm({
                title: `Delete the release “${r.title}”?`,
                body: <p>Only this manually added release record is removed. The game and its source files are unchanged, and the audit history is retained.</p>,
                confirmLabel: "Delete release",
                destructive: true,
                onConfirm: async () => {
                  await api(`/releases/${r.id}?expectedVersion=${r.version}`, { method: "DELETE" });
                  setReleases((items) => items.filter((item) => item.id !== r.id));
                  setReleaseMessage("Manual release deleted; its audit history was retained.");
                },
              })}>Delete</button></span>}
            </div>
          ))
        ) : (
          <p>No stored versions are linked yet.</p>
        )}
        {releaseMessage && <p className="inline-status" role="status">{releaseMessage}</p>}
      </DetailSection>}
      {detailTab === "media" && <MediaPanel game={game} items={media} setItems={setMedia} />}
      {detailTab === "relations" && <RelationsPanel game={game} items={relations} setItems={setRelations} />}
      {detailTab === "achievements" && <AchievementsPanel progress={achievements} />}
      {detailTab === "files" && <DetailSection title="Stored files and integrity">
        <p>
          Open the Advanced Files view to inspect physical paths and content
          identities.
        </p>
        <a href={href("Library", "files")}>Browse files</a>
      </DetailSection>}
      {detailTab === "files" && <DetailSection title="Issues or attention">
        <p>
          No game-level issue is currently attached to this record. Related file
          problems remain visible in Attention.
        </p>
      </DetailSection>}
      {detailTab === "artwork" && <DetailSection title="Artwork quality">
        <p>The selected cover retains its source, checksum, dimensions, match method and verification state. Low-quality or non-portrait images are exposed in the artwork review queue.</p>
        <span className="artwork-source">Current source: {artworkInfo?.source ?? "Generated"}</span>
        {artworkCandidates.length > 0 && <div className="artwork-candidates">
          {artworkCandidates.map((candidate) => <article key={candidate.id} className={candidate.selected ? "selected" : ""}>
            <Cover gameId={game.id} title={game.title} candidateId={candidate.id} platform={candidate.platform ?? artworkPlatform} />
            <div><b>{candidate.source}</b><small>{candidate.width ?? "?"}×{candidate.height ?? "?"} · quality {candidate.qualityScore} · {candidate.confidence}</small></div>
            {candidate.selected ? <span className="status-pill good">Selected</span> : <button onClick={async () => { await api(`/games/${game.id}/artwork-candidates/${candidate.id}/select`, { method: "POST" }); setArtworkCandidates((items) => items.map((item) => ({ ...item, selected: item.id === candidate.id }))); setArtworkVersion((value) => value + 1); }}>Use cover</button>}
          </article>)}
        </div>}
      </DetailSection>}
      {detailTab === "provenance" && <details open>
        <summary>Technical details</summary>
        <div className="technical">
          {" "}
          <h4>Why Ludarium thinks this</h4>
          {claims.length ? (
            claims.map((c) => (
              <div className="detail-row" key={c.id}>
                <span>
                  <b>{c.value}</b>
                  <small>
                    {c.sourceType} · {c.confidence}
                    {c.manualLock ? " · manually locked" : ""}
                  </small>
                </span>
              </div>
            ))
          ) : (
            <p>No identity claims recorded.</p>
          )}
          <small>Record version {game.version}</small>
        </div>
      </details>}
      </div>
    </Overlay>
  );
}
function LibraryStatePanel({ game, state, setState, tags, setTags, collections }: {
  game: Game; state: GameUserState; setState: (state: GameUserState) => void;
  tags: GameTag[]; setTags: (tags: GameTag[]) => void; collections: GameGroup[];
}) {
  const [draft, setDraft] = useState(state);
  const [tag, setTag] = useState("");
  const [message, setMessage] = useState("");
  useEffect(() => setDraft(state), [state]);
  async function save(event: React.FormEvent) {
    event.preventDefault();
    setMessage("Saving your library state…");
    try {
      const saved = await api<GameUserState>(`/games/${game.id}/state`, { method: "PUT", body: JSON.stringify({ state: { favorite: draft.favorite, status: draft.status, rating: draft.rating, difficulty: draft.difficulty, completionPercent: draft.completionPercent, notes: draft.notes, playCount: draft.playCount, lastPlayedAt: draft.lastPlayedAt }, expectedVersion: state.version }) });
      setState(saved); setDraft(saved); setMessage("Personal state saved.");
    } catch (error) { setMessage(error instanceof Error ? error.message : "State could not be saved."); }
  }
  return <>
    <DetailSection title="Your library state">
      <form className="game-state-form" onSubmit={(event) => void save(event)}>
        <label className="choice favorite-choice"><input type="checkbox" checked={draft.favorite} onChange={(event) => setDraft({ ...draft, favorite: event.target.checked })} /><span><b>Favorite</b><small>Feature this game in your personal library.</small></span></label>
        <label className="field"><span>Play status</span><select value={draft.status} onChange={(event) => setDraft({ ...draft, status: event.target.value as GameUserState["status"] })}>{["None", "Backlog", "Playing", "Paused", "Completed", "Abandoned"].map((status) => <option key={status}>{status}</option>)}</select></label>
        <label className="field"><span>Rating · 1–10</span><input type="number" min="1" max="10" value={draft.rating ?? ""} onChange={(event) => setDraft({ ...draft, rating: event.target.value ? Number(event.target.value) : null })} /></label>
        <label className="field"><span>Difficulty · 1–10</span><input type="number" min="1" max="10" value={draft.difficulty ?? ""} onChange={(event) => setDraft({ ...draft, difficulty: event.target.value ? Number(event.target.value) : null })} /></label>
        <label className="field"><span>Completion · %</span><input type="number" min="0" max="100" step="0.1" value={draft.completionPercent ?? ""} onChange={(event) => setDraft({ ...draft, completionPercent: event.target.value ? Number(event.target.value) : null })} /></label>
        <label className="field"><span>Play count</span><input type="number" min="0" value={draft.playCount} onChange={(event) => setDraft({ ...draft, playCount: Number(event.target.value) })} /></label>
        <label className="field state-notes"><span>Notes</span><textarea rows={4} value={draft.notes ?? ""} onChange={(event) => setDraft({ ...draft, notes: event.target.value || null })} /></label>
        <button className="primary">Save library state</button>{message && <small role="status">{message}</small>}
      </form>
    </DetailSection>
    <DetailSection title="Tags and collections">
      <form className="inline-form" onSubmit={async (event) => { event.preventDefault(); if (!tag.trim()) return; const created = await api<GameTag>(`/games/${game.id}/tags`, { method: "POST", body: JSON.stringify({ name: tag }) }); setTags([...tags, created]); setTag(""); }}><input aria-label="New tag" value={tag} onChange={(event) => setTag(event.target.value)} placeholder="co-op, childhood, backlog…" /><button>Add tag</button></form>
      <div className="tag-cloud">{tags.length === 0 ? <small>No tags yet.</small> : tags.map((item) => <button key={item.id} title="Remove tag" onClick={async () => { await api(`/games/${game.id}/tags/${item.id}`, { method: "DELETE" }); setTags(tags.filter((tagItem) => tagItem.id !== item.id)); }}><span data-l10n="off">{item.name}</span><span aria-hidden="true"> ×</span></button>)}</div>
      <div className="collection-membership"><b>Add to a hand-picked collection</b>{collections.filter((collection) => collection.kind === "Static").length === 0 ? <small>Create a static collection from the Collections view first.</small> : collections.filter((collection) => collection.kind === "Static").map((collection) => <button key={collection.id} onClick={async () => { try { await api(`/collections/${collection.id}/games`, { method: "POST", body: JSON.stringify({ gameId: game.id }) }); setMessage(`Added to ${collection.name}.`); dispatchEvent(new Event("ludarium:collections")); } catch (error) { setMessage(error instanceof Error ? error.message : "Collection could not be updated."); } }}><span data-l10n="off">{collection.name}</span><strong>+</strong></button>)}</div>
    </DetailSection>
  </>;
}

/** Hidden for a game without a browser ROM or with a dedicated player: there is nothing to set. */
function GameEmulatorPanel({ gameId }: { gameId: string }) {
  const [settings, setSettings] = useState<GameEmulatorSettings | null>(null);
  const [options, setOptions] = useState<EmulatorOption[]>([]);
  const [values, setValues] = useState<EmulatorValues>({});
  const [message, setMessage] = useState("");
  const [saving, setSaving] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void Promise.all([
      api<GameEmulatorSettings>(`/games/${gameId}/emulator-settings`, { signal: controller.signal }),
      api<EmulatorSettingsOverview>("/emulator-settings", { signal: controller.signal }),
    ]).then(([next, overview]) => { setSettings(next); setValues(next.values); setOptions(overview.options); })
      .catch(() => { if (!controller.signal.aborted) setSettings(null); });
    return () => controller.abort();
  }, [gameId]);
  if (!settings?.configurable) return null;
  const changed = JSON.stringify(values) !== JSON.stringify(settings.values);
  async function save(event: React.FormEvent) {
    event.preventDefault();
    setSaving(true);
    setMessage("");
    try {
      const saved = await api<GameEmulatorSettings>(`/games/${gameId}/emulator-settings`, {
        method: "PUT", body: JSON.stringify({ values, expectedVersion: settings!.version }),
      });
      setSettings(saved);
      setValues(saved.values);
      setMessage("Saved. It applies the next time this game starts.");
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The settings could not be saved.");
    } finally {
      setSaving(false);
    }
  }
  return <DetailSection title="Emulator settings">
    <p>Only what differs from the {platformName(settings.platform ?? "")} defaults in Settings.</p>
    <form onSubmit={(event) => void save(event)}>
      <EmulatorOptionFields options={options} values={values} inherited={settings.inherited} unsetLabel="Emulator default" idPrefix="game-emulator" onChange={setValues} />
      <div className="dialog-actions"><button className="primary" disabled={!changed || saving}>{saving ? "Saving…" : "Save"}</button></div>
    </form>
    {message && <p className="inline-status" role="status">{message}</p>}
  </DetailSection>;
}

export function GameDataPanel({ game, items, setItems }: {
  game: Game;
  items: GameDataItem[];
  setItems: React.Dispatch<React.SetStateAction<GameDataItem[]>>;
}) {
  const [kind, setKind] = useState<GameDataItem["entry"]["kind"]>("Save");
  const [name, setName] = useState("");
  const [emulator, setEmulator] = useState("");
  const [device, setDevice] = useState("");
  const [notes, setNotes] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const [message, setMessage] = useState("");
  const [uploading, setUploading] = useState(false);
  const saves = items.filter((item) => item.entry.kind === "Save").length;
  const states = items.length - saves;
  const totalBytes = items.reduce((total, item) => total + item.currentRevision.length, 0);

  async function createEntry(event: React.FormEvent) {
    event.preventDefault();
    if (!file) return;
    setUploading(true);
    setMessage("Encrypting the evidence trail and storing this file in Ludarium’s protected vault…");
    try {
      const entryId = crypto.randomUUID();
      const revisionId = crypto.randomUUID();
      const upload = gameDataRevisionRequest(game.id, entryId, revisionId,
        { kind, name, emulator, device, notes }, file.name, 0);
      const created = await apiUpload<GameDataItem>(upload.path, file, upload.headers);
      setItems((current) => [...current, created].sort((left, right) => left.entry.name.localeCompare(right.entry.name)));
      setName(""); setEmulator(""); setDevice(""); setNotes(""); setFile(null);
      setMessage(`${kind === "Save" ? "Save" : "Savestate"} stored as revision 1. The source library was not touched.`);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "Game data could not be stored.");
    } finally {
      setUploading(false);
    }
  }

  return <DetailSection title="Game Data Vault">
    <div className="vault-intro">
      <div><span className="eyebrow">Kept by Ludarium, with every version</span><h4>Your saves, with an evidence trail</h4><p>Files are stored as opaque data in Ludarium, never executed or copied into the read-only game library.</p></div>
      <div className="vault-summary" aria-label="Game data summary"><span><b>{saves}</b><small>saves</small></span><span><b>{states}</b><small>states</small></span><span><b>{bytes(totalBytes)}</b><small>current data</small></span></div>
    </div>
    <form className="vault-composer" onSubmit={(event) => void createEntry(event)}>
      <label className="field"><span>Type</span><select value={kind} onChange={(event) => setKind(event.target.value as GameDataItem["entry"]["kind"])}><option value="Save">Save file</option><option value="SaveState">Savestate</option></select></label>
      <label className="field"><span>Name</span><input required maxLength={120} value={name} onChange={(event) => setName(event.target.value)} placeholder="Main campaign · Slot 1" /></label>
      <label className="field"><span>Emulator or core</span><input maxLength={80} value={emulator} onChange={(event) => setEmulator(event.target.value)} placeholder="RetroArch · mGBA" /></label>
      <label className="field"><span>Device</span><input maxLength={80} value={device} onChange={(event) => setDevice(event.target.value)} placeholder="Steam Deck" /></label>
      <label className="field vault-notes"><span>Notes</span><textarea rows={2} maxLength={1000} value={notes} onChange={(event) => setNotes(event.target.value)} placeholder="Before the final dungeon…" /></label>
      <label className="field vault-file"><span>Save or state file · max 64 MiB</span><input required type="file" onChange={(event) => setFile(event.target.files?.[0] ?? null)} /></label>
      <button className="primary" disabled={uploading || !name.trim() || !file}>{uploading ? "Storing…" : "Add to vault"}</button>
    </form>
    {message && <p className="inline-status" role="status">{message}</p>}
    {items.length === 0
      ? <Empty title="The vault is empty" text="Upload a save or savestate to create an immutable first revision outside the source library." />
      : <div className="vault-list">{items.map((item) => <GameDataCard key={item.entry.id} game={game} item={item}
          onUpdated={(updated) => setItems((current) => current.map((candidate) => candidate.entry.id === updated.entry.id ? updated : candidate))}
          onDeleted={(entryId) => setItems((current) => current.filter((candidate) => candidate.entry.id !== entryId))} />)}</div>}
  </DetailSection>;
}

function GameDataCard({ game, item, onUpdated, onDeleted }: {
  game: Game; item: GameDataItem; onUpdated: (item: GameDataItem) => void; onDeleted: (entryId: string) => void;
}) {
  const confirmation = useConfirm();
  const [revisions, setRevisions] = useState<GameDataRevision[] | null>(null);
  const [historyLoading, setHistoryLoading] = useState(false);
  const [message, setMessage] = useState("");
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState({ name: item.entry.name, emulator: item.entry.emulator ?? "", device: item.entry.device ?? "", notes: item.entry.notes ?? "" });
  const [revisionUploading, setRevisionUploading] = useState(false);
  const revisionInput = useRef<HTMLInputElement>(null);

  async function loadHistory() {
    if (revisions || historyLoading) return;
    setHistoryLoading(true);
    try {
      const page = await api<Page<GameDataRevision>>(`/games/${game.id}/data/${item.entry.id}/revisions?page=1&pageSize=100`);
      setRevisions(page.items);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "Revision history could not be loaded.");
    } finally {
      setHistoryLoading(false);
    }
  }

  async function uploadRevision(file: File) {
    setRevisionUploading(true);
    setMessage("Storing a new immutable revision…");
    try {
      const revisionId = crypto.randomUUID();
      const upload = gameDataRevisionRequest(game.id, item.entry.id, revisionId,
        { kind: item.entry.kind, name: item.entry.name, emulator: item.entry.emulator ?? "", device: item.entry.device ?? "", notes: item.entry.notes ?? "" },
        file.name, item.entry.version);
      const updated = await apiUpload<GameDataItem>(upload.path, file, upload.headers);
      onUpdated(updated);
      setRevisions(null);
      setMessage(`Revision ${updated.currentRevision.sequence} stored with SHA-256 evidence.`);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The revision could not be stored.");
    } finally {
      setRevisionUploading(false);
    }
  }

  async function saveMetadata(event: React.FormEvent) {
    event.preventDefault();
    try {
      const updated = await api<GameDataItem>(`/games/${game.id}/data/${item.entry.id}`, { method: "PUT", body: JSON.stringify({ metadata: draft, expectedVersion: item.entry.version }) });
      onUpdated(updated); setEditing(false); setMessage("Vault metadata updated; file history is unchanged.");
    } catch (error) { setMessage(error instanceof Error ? error.message : "Metadata could not be saved."); }
  }

  return <article className="vault-card">
    {confirmation.dialog}
    <header><span className={`vault-kind ${item.entry.kind === "SaveState" ? "state" : ""}`}>{item.entry.kind === "Save" ? "SAVE" : "STATE"}</span><div><h4 data-l10n="off">{item.entry.name}</h4><p data-l10n={item.entry.emulator || item.entry.device ? "off" : undefined}>{[item.entry.emulator, item.entry.device].filter(Boolean).join(" · ") || "No emulator or device label"}</p></div><strong>r{item.currentRevision.sequence}</strong></header>
    {item.entry.notes && <p className="vault-card-notes" data-l10n="off">{item.entry.notes}</p>}
    <div className="vault-evidence"><span><small>Current file</small><b data-l10n="off">{item.currentRevision.fileName}</b></span><span><small>Size</small><b>{bytes(item.currentRevision.length)}</b></span><span><small>SHA-256</small><code title={item.currentRevision.sha256}>{item.currentRevision.sha256.slice(0, 12)}…</code></span><span><small>Stored</small><b>{formatDateTime(item.currentRevision.createdAt)}</b></span></div>
    <div className="inline-actions vault-actions">
      <button onClick={() => void apiDownload(`/games/${game.id}/data/${item.entry.id}/revisions/${item.currentRevision.id}/content`, item.currentRevision.fileName)}>Download current</button>
      <input ref={revisionInput} hidden disabled={revisionUploading} type="file" onChange={(event) => { const file = event.target.files?.[0]; if (file) void uploadRevision(file); event.target.value = ""; }} />
      <button className="secondary" disabled={revisionUploading} onClick={() => revisionInput.current?.click()}>{revisionUploading ? "Storing…" : "New revision"}</button>
      <button className="secondary" onClick={() => { setDraft({ name: item.entry.name, emulator: item.entry.emulator ?? "", device: item.entry.device ?? "", notes: item.entry.notes ?? "" }); setEditing((value) => !value); }}>Edit details</button>
      <button className="danger" onClick={() => confirmation.confirm({
        title: `Delete “${item.entry.name}”?`,
        body: <p>All {item.entry.revisionCount} stored {item.entry.revisionCount === 1 ? "revision" : "revisions"} are removed from Ludarium's own storage. Nothing in your game library is touched.</p>,
        confirmLabel: "Delete vault entry",
        destructive: true,
        onConfirm: async () => {
          await api(`/games/${game.id}/data/${item.entry.id}?expectedVersion=${item.entry.version}`, { method: "DELETE" });
          onDeleted(item.entry.id);
        },
      })}>Delete</button>
    </div>
    {editing && <form className="vault-metadata" onSubmit={(event) => void saveMetadata(event)}><label className="field"><span>Name</span><input required maxLength={120} value={draft.name} onChange={(event) => setDraft({ ...draft, name: event.target.value })} /></label><label className="field"><span>Emulator</span><input maxLength={80} value={draft.emulator} onChange={(event) => setDraft({ ...draft, emulator: event.target.value })} /></label><label className="field"><span>Device</span><input maxLength={80} value={draft.device} onChange={(event) => setDraft({ ...draft, device: event.target.value })} /></label><label className="field vault-notes"><span>Notes</span><textarea rows={2} maxLength={1000} value={draft.notes} onChange={(event) => setDraft({ ...draft, notes: event.target.value })} /></label><div className="dialog-actions"><button type="button" onClick={() => setEditing(false)}>Cancel</button><button className="primary">Save details</button></div></form>}
    <details className="vault-history" onToggle={(event) => { if (event.currentTarget.open) void loadHistory(); }}><summary>{item.entry.revisionCount} {item.entry.revisionCount === 1 ? "revision" : "revisions"} · immutable history</summary>{historyLoading ? <Loading /> : revisions && <div>{revisions.map((revision) => <div className="vault-revision" key={revision.id}><span><b>Revision {revision.sequence}</b><small>{revision.fileName} · {bytes(revision.length)} · {formatDateTime(revision.createdAt)}</small></span><code title={revision.sha256}>{revision.sha256.slice(0, 12)}…</code><button onClick={() => void apiDownload(`/games/${game.id}/data/${item.entry.id}/revisions/${revision.id}/content`, revision.fileName)}>Download</button></div>)}</div>}</details>
    {message && <p className="inline-status" role="status">{message}</p>}
  </article>;
}

function gameDataRevisionRequest(gameId: string, entryId: string, revisionId: string,
  metadata: { kind: GameDataItem["entry"]["kind"]; name: string; emulator: string; device: string; notes: string },
  fileName: string, expectedVersion: number) {
  const json = JSON.stringify({ ...metadata, fileName, expectedVersion });
  const encoded = new TextEncoder().encode(json);
  let binary = "";
  for (const byte of encoded) binary += String.fromCharCode(byte);
  return {
    path: `/games/${gameId}/data/${entryId}/revisions/${revisionId}`,
    headers: { "X-Ludarium-Game-Data": btoa(binary) },
  };
}

function MediaPanel({ game, items, setItems }: { game: Game; items: GameMedia[]; setItems: (items: GameMedia[]) => void }) {
  const [kind, setKind] = useState<GameMedia["kind"]>("Screenshot");
  const [title, setTitle] = useState("");
  const [location, setLocation] = useState("");
  const [message, setMessage] = useState("");
  const upload = useRef<HTMLInputElement>(null);
  const load = () => api<GameMedia[]>(`/games/${game.id}/media`).then(setItems);
  async function deleteItem(item: GameMedia) {
    await api(`/games/${game.id}/media/${item.id}`, { method: "DELETE" });
    setItems(items.filter((media) => media.id !== item.id));
  }
  return <DetailSection title="Media shelf">
    <p>Screenshots, manuals and supplemental media live in Ludarium’s app-owned cache or remain external HTTPS links. Source libraries are never touched.</p>
    <div className="media-composer">
      <label className="field"><span>Role</span><select value={kind} onChange={(event) => setKind(event.target.value as GameMedia["kind"])}>{["Screenshot", "Manual", "Background", "Logo", "Video", "Soundtrack"].map((value) => <option key={value}>{value}</option>)}</select></label>
      <label className="field"><span>Title</span><input value={title} onChange={(event) => setTitle(event.target.value)} placeholder="Player guide" /></label>
      <label className="field media-url"><span>External HTTPS URL</span><input type="url" value={location} onChange={(event) => setLocation(event.target.value)} placeholder="https://…" /></label>
      <button disabled={!title.trim() || !location.trim()} onClick={async () => { const created = await api<GameMedia>(`/games/${game.id}/media/external`, { method: "POST", body: JSON.stringify({ kind, title, location, provider: "Manual", externalId: null }) }); setItems([...items, created]); setTitle(""); setLocation(""); }}>Add link</button>
      <input ref={upload} hidden type="file" accept={kind === "Manual" ? "application/pdf" : "image/jpeg,image/png,image/webp"} onChange={async (event) => { const file = event.target.files?.[0]; if (!file || !title.trim()) return; setMessage("Uploading to the protected Ludarium cache…"); try { await apiUpload<GameMedia>(`/games/${game.id}/media/${crypto.randomUUID()}?kind=${encodeURIComponent(kind)}&title=${encodeURIComponent(title)}`, file); await load(); setTitle(""); setMessage("Media saved outside the source library."); } catch (error) { setMessage(error instanceof Error ? error.message : "Media could not be uploaded."); } finally { event.target.value = ""; } }} />
      <button className="secondary" disabled={!title.trim() || !["Screenshot", "Manual", "Background", "Logo"].includes(kind)} onClick={() => upload.current?.click()}>{kind === "Manual" ? "Upload PDF" : "Upload image"}</button>
    </div>
    {message && <p className="inline-status" role="status">{message}</p>}
    {items.length === 0 ? <Empty title="No supplemental media" text="Add a trusted HTTPS link or upload an app-owned image/manual." /> : <div className="media-list">{items.map((item) => <article key={item.id}><span className="media-kind">{item.kind}</span><span><b data-l10n="off">{item.title}</b><small>{item.source}{item.provider ? ` · ${item.provider}` : ""}{item.length ? ` · ${bytes(item.length)}` : ""}</small></span>{item.appOwned ? <button onClick={() => void apiDownload(`/games/${game.id}/media/${item.id}/content`, item.title + (item.contentType === "application/pdf" ? ".pdf" : ""))}>Open</button> : <a className="button" href={item.location ?? "#"} target="_blank" rel="noreferrer">Open</a>}<button aria-label={`Delete ${item.title}`} onClick={() => void deleteItem(item)}>Delete</button></article>)}</div>}
  </DetailSection>;
}

function RelationsPanel({ game, items, setItems }: { game: Game; items: GameRelation[]; setItems: (items: GameRelation[]) => void }) {
  const [kind, setKind] = useState<GameRelation["kind"]>("Extra");
  const [title, setTitle] = useState("");
  return <DetailSection title="Related content">
    <p>Record DLC, mods, translations, manuals and related editions without changing or merging any physical file.</p>
    <form className="inline-form relation-form" onSubmit={async (event) => { event.preventDefault(); const created = await api<GameRelation>(`/games/${game.id}/relations`, { method: "POST", body: JSON.stringify({ kind, title, relatedGameId: null, artifactId: null }) }); setItems([...items, created]); setTitle(""); }}><select aria-label="Relationship type" value={kind} onChange={(event) => setKind(event.target.value as GameRelation["kind"])}>{["Dlc", "Mod", "Hack", "Patch", "Translation", "Expansion", "Manual", "Extra", "Sequel", "Prequel"].map((value) => <option key={value}>{value}</option>)}</select><input aria-label="Related content title" required value={title} onChange={(event) => setTitle(event.target.value)} placeholder="Related content title" /><button>Add relationship</button></form>
    {items.length === 0 ? <Empty title="No relationships recorded" text="Add explicit relationships when editions or supplemental content belong together." /> : <div className="simple-list">{items.map((item) => <article key={item.id}><span><b data-l10n="off">{item.title}</b><small>{item.kind} · {item.sourceType} · {item.confidence}</small></span>{item.manualLock && <button onClick={async () => { await api(`/games/${game.id}/relations/${item.id}`, { method: "DELETE" }); setItems(items.filter((relation) => relation.id !== item.id)); }}>Remove</button>}</article>)}</div>}
  </DetailSection>;
}

function AchievementsPanel({ progress }: { progress: GameAchievementProgress | null }) {
  if (!progress) return <DetailSection title="Achievements"><Empty title="No achievement snapshot" text="Configure RetroAchievements and queue a metadata refresh to cache supported achievements." /></DetailSection>;
  const percent = progress.total ? Math.round(progress.earned / progress.total * 100) : 0;
  return <DetailSection title="Achievements">
    <div className="achievement-summary"><span><b>{progress.earned}</b><small>earned</small></span><span><b>{progress.total}</b><small>available</small></span><span><b>{percent}%</b><small>complete</small></span><div className="progress"><i style={{ width: `${percent}%` }} /></div></div>
    <small>Cached from {progress.provider} · updated {formatDateTime(progress.updatedAt)}</small>
    <div className="achievement-list">{progress.achievements.map((achievement) => <article className={achievement.unlocked ? "unlocked" : "locked"} key={achievement.id}><AchievementBadge url={achievement.badgeUrl} title={achievement.title} /><span><b data-l10n="off">{achievement.title}</b><small data-l10n={achievement.description ? "off" : undefined}>{achievement.description || "No description"}</small></span><strong>{achievement.points} pts</strong><em>{achievement.unlocked ? "Unlocked" : "Locked"}</em></article>)}</div>
  </DetailSection>;
}

function AchievementBadge({ url, title }: { url: string | null; title: string }) {
  const [failed, setFailed] = useState(false);
  return url && !failed
    ? <img src={url} alt="" loading="lazy" referrerPolicy="no-referrer" onError={() => setFailed(true)} />
    : <i className="achievement-badge-fallback" aria-hidden="true">{title.slice(0, 1).toUpperCase()}</i>;
}
function DetailSection({
  title,
  children,
}: {
  title: string;
  children: React.ReactNode;
}) {
  return (
    <section className="detail-section">
      <h3>{title}</h3>
      {children}
    </section>
  );
}
function CreateGame({
  onClose,
  onCreate,
  returnFocus,
}: {
  onClose: () => void;
  onCreate: (title: string) => Promise<void>;
  returnFocus: HTMLElement | null;
}) {
  const [title, setTitle] = useState("");
  const [busy, setBusy] = useState(false);
  return (
    <Overlay
      kind="dialog"
      title="Add a game"
      onClose={onClose}
      returnFocus={returnFocus}
    >
      <form
        className="focused-form"
        onSubmit={async (e) => {
          e.preventDefault();
          setBusy(true);
          await onCreate(title);
        }}
      >
        <p>
          Create a catalog record when a scan or identification catalog cannot
          provide one.
        </p>
        <label className="field">
          <span>Game title</span>
          <input
            autoFocus
            required
            value={title}
            onChange={(e) => setTitle(e.target.value)}
          />
        </label>
        <div className="dialog-actions">
          <button type="button" onClick={onClose}>
            Cancel
          </button>
          <button className="primary" disabled={busy}>
            {busy ? "Adding…" : "Add game"}
          </button>
        </div>
      </form>
    </Overlay>
  );
}
function Platforms({ selected }: { selected?: string }) {
  const [items, setItems] = useState<PlatformSummary[] | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setLoadError("");
    api<PlatformSummary[]>("/platforms", { signal: controller.signal })
      .then((next) => { if (!controller.signal.aborted) setItems(next); })
      .catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Platforms could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  return (
    <>
      <div className="platform-overview-heading">
        <h2>Your platforms</h2>
        <p>
          Select a platform to browse only the games filed in that collection.
        </p>
      </div>
      {loadError && !items ? (
        <LoadFailure title="Platforms couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : !items ? (
        <Skeleton variant="cards" count={6} label="Loading platforms…" />
      ) : !items.length ? (
        <Empty
          title="No platforms yet"
          text="Platforms appear once a scan identifies games in a library. Nothing in your sources is changed."
          action={<a className="button primary" href={href("Activity", "scans")}>Open scans</a>}
          visual="library"
        />
      ) : (
      <div className="platform-grid">
        {items.map((p) => (
          <a
            className={selected === p.platform ? "selected" : ""}
            href={`${href("Library", "games")}&platform=${encodeURIComponent(p.platform)}`}
            key={p.platform}
          >
            <PlatformVisual platform={p.platform} />
            <span className="platform-card-title">
              <b>{platformName(p.platform)}</b>
              <small>{platformPresentation(p.platform).category}</small>
            </span>
            <span className="platform-facts">
              <span>
                <small>Games</small><b>{formatNumber(p.games)}</b>
              </span>
              <span>
                <small>Files</small><b>{formatNumber(p.artifacts)}</b>
              </span>
              <span>
                <small>Storage</small><b>{bytes(p.bytes)}</b>
              </span>
            </span>
            <span className="platform-open">
              <i className="status-dot good" aria-hidden="true" /> Browse games <strong aria-hidden="true">→</strong>
            </span>
          </a>
        ))}
      </div>
      )}
    </>
  );
}
function Files({
  windows = false,
  initialId,
}: {
  windows?: boolean;
  initialId?: string;
}) {
  const [data, setData] = useState<Page<Artifact> | null>(null);
  // The Windows view is scoped to PC/ folders by the query it sends, not by text the operator has to
  // notice and delete in the search box.
  const [q, setQ] = useState("");
  const [page, setPage] = useState(1);
  const [selected, setSelected] = useState<ArtifactDetails | null>(null);
  const [loadError, setLoadError] = useState("");
  const [detailError, setDetailError] = useState("");
  const [detailAttempt, setDetailAttempt] = useState(0);
  const [reloadVersion, setReloadVersion] = useState(0);
  const trigger = useRef<HTMLElement | null>(null);
  useEffect(() => {
    let live = true;
    const query = windows ? `PC/${q}` : q;
    const t = setTimeout(
      () =>
        api<Page<Artifact>>(
          `/artifacts?q=${encodeURIComponent(query)}&page=${page}&pageSize=50`,
        ).then((d) => {
          if (!live) return;
          setData(d);
          setLoadError("");
        }).catch((error) => {
          if (live) setLoadError(error instanceof Error ? error.message : "Files could not be loaded.");
        }),
      160,
    );
    return () => { live = false; clearTimeout(t); };
  }, [q, page, reloadVersion]);
  useEffect(() => {
    setSelected(null);
    setDetailError("");
    if (!initialId) return;
    const controller = new AbortController();
    void api<ArtifactDetails>(`/artifacts/${initialId}`, { signal: controller.signal }).then((details) => {
      if (!controller.signal.aborted) setSelected(details);
    }).catch((error) => {
      if (!controller.signal.aborted) setDetailError(error instanceof Error ? error.message : "The file details could not be opened.");
    });
    return () => controller.abort();
  }, [initialId, detailAttempt]);
  function closeFileDetails() {
    setSelected(null);
    if (history.state?.ludariumOverlay === "file" && history.state?.ludariumOverlayFrom) history.back();
    else location.hash = href("Library", windows ? "windows" : "files");
  }
  return (
    <>
      {!windows && (
        <div className="advanced-note">
          <b>Advanced file view</b>
          <span>
            Use this when you need paths, hashes or analyzer details. Games
            remain the recommended browsing view.
          </span>
        </div>
      )}
      <div className="collection-toolbar file-toolbar">
        <label className="field search-field">
          <span>{windows ? "Find installers in PC folders" : "Find files or paths"}</span>
          <input
            value={q}
            onChange={(e) => {
              setQ(e.target.value);
              setPage(1);
            }}
            placeholder={windows ? "Installer or folder name" : "File name, folder or hash"}
            autoComplete="off"
          />
        </label>
        <span className="result-count" aria-live="polite">
          {data ? countOf(data.total, "file", "files") : "Counting files…"}
        </span>
      </div>
      {initialId && !selected && !detailError && <p role="status">Opening file details…</p>}
      {detailError && <div className="library-load-notice error" role="alert"><span><strong>File details could not be opened.</strong> {detailError}</span>
        <button className="secondary compact" onClick={() => setDetailAttempt((attempt) => attempt + 1)}>Try again</button></div>}
      {loadError && !data ? (
        <LoadFailure title={windows ? "Windows installers couldn’t be loaded" : "Files couldn’t be loaded"} text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : !data ? (
        <Skeleton variant="rows" count={8} label="Loading files…" />
      ) : !data.total ? (
        <Empty
          title={q ? "No files match this search" : windows ? "No Windows installers found" : "No files indexed"}
          text={q ? "Try a shorter part of the name or path." : "Run a scan on an available library."}
        />
      ) : (
        <div className="file-list">
          <div className="file-head" aria-hidden="true">
            <span>Name</span>
            <span>Platform / type</span>
            <span>Location</span>
            <span>Size</span>
            <span>Status</span>
          </div>
          {data.items.map((a) => (
            <button
              key={a.id}
              onClick={(event) => {
                trigger.current = event.currentTarget;
                openFileDetails(a.id, windows);
              }}
            >
              <span>
                <b data-l10n="off">{a.relativePath.split("/").pop()}</b>
              </span>
              <span>
                {platformName(a.platform)}
                <small>{a.mediaType}</small>
              </span>
              <span data-l10n="off" title={a.relativePath}>{a.relativePath}</span>
              <span>{bytes(a.size)}</span>
              <span>
                <i
                  className={`status-dot ${a.state === "Present" ? "good" : "warn"}`}
                />
                {a.state}
              </span>
            </button>
          ))}
        </div>
      )}
      {data && data.total > data.pageSize && (
        <Pager data={data} page={page} setPage={setPage} />
      )}{" "}
      {selected && (
        <FileDrawer
          data={selected}
          onClose={closeFileDetails}
          returnFocus={trigger.current}
        />
      )}
    </>
  );
}
function FileDrawer({
  data,
  onClose,
  returnFocus,
}: {
  data: ArtifactDetails;
  onClose: () => void;
  returnFocus: HTMLElement | null;
}) {
  const a = data.artifact;
  const [libraryNames, setLibraryNames] = useState<Map<string, string>>(new Map());
  const hasOtherLibraries = data.duplicates.some((copy) => copy.libraryId && copy.libraryId !== data.library.id);
  useEffect(() => {
    if (!hasOtherLibraries) return;
    const controller = new AbortController();
    void api<Library[]>("/libraries", { signal: controller.signal }).then((libraries) => {
      if (!controller.signal.aborted) setLibraryNames(new Map(libraries.map((library) => [library.id, library.name])));
    }).catch(() => undefined); // The library ID still distinguishes identical paths when a name is unavailable.
    return () => controller.abort();
  }, [hasOtherLibraries]);
  const identity = data.contentBlob;
  const sha256 = identity?.sha256 ?? a.sha256;
  return (
    <Overlay
      title={a.relativePath.split("/").pop() || a.relativePath}
      localizeTitle={false}
      onClose={onClose}
      returnFocus={returnFocus}
    >
      <p className="path">
        <span data-l10n="off">{data.library.name} · {a.relativePath}</span>
      </p>
      <div className="fact-grid">
        <span>
          <small>Type</small>
          <b>{a.mediaType}</b>
        </span>
        <span>
          <small>Platform</small>
          <b>{platformName(a.platform)}</b>
        </span>
        <span>
          <small>Size</small>
          <b>{bytes(a.size)}</b>
        </span>
        <span>
          <small>Status</small>
          <b>{a.state}</b>
        </span>
      </div>
      <DetailSection title="Content identity">
        <dl className="artifact-hashes">
          <div><dt>SHA-256</dt><dd>{sha256 ? <code data-l10n="off">{sha256}</code> : "No recorded hash"}</dd></div>
          {identity?.sha1 && <div><dt>SHA-1</dt><dd><code data-l10n="off">{identity.sha1}</code></dd></div>}
          {identity?.crc32 && <div><dt>CRC32</dt><dd><code data-l10n="off">{identity.crc32}</code></dd></div>}
          <div><dt>Content hash verified</dt><dd>{identity?.verifiedAt
            ? <time dateTime={identity.verifiedAt}>{formatDateTime(identity.verifiedAt)}</time> : "Not recorded"}</dd></div>
          <div><dt>File last seen</dt><dd>{a.lastSeenAt
            ? <time dateTime={a.lastSeenAt}>{formatDateTime(a.lastSeenAt)}</time> : "Not recorded"}</dd></div>
        </dl>
      </DetailSection>
      <DetailSection title="Related files">
        <p>
          <span>{countOf(data.bundles.length, "related-file group", "related-file groups")}</span>
          {sha256 && <> · <span>{countOf(data.duplicates.length, "exact duplicate", "exact duplicates")}</span></>}
        </p>
        {data.bundles.map((b) => (
          <section key={b.id} className="artifact-bundle">
            <h4 data-l10n="off">{b.name}</h4>
            <p><span>{b.kind}</span> · <span>{b.state}</span></p>
            {b.findings.length > 0 && <EvidenceList title="Bundle findings" items={b.findings} render={(finding) =>
              <li key={finding}><span data-l10n="off">{finding}</span></li>} />}
            <EvidenceList title="Bundle members" items={b.members} render={(member) => <li key={`${member.sequence}-${member.artifactId}`}>
              {member.artifactId === a.id ? <b data-l10n="off">{a.relativePath}</b>
                : <a href={href("Library", "files", member.artifactId)} data-l10n="off">{member.evidence || member.artifactId}</a>}
              <small><span>{member.role}</span>{member.required !== undefined && <> · <span>{member.required ? "Required member" : "Optional member"}</span></>}</small>
            </li>} />
          </section>
        ))}
        {data.archiveMembers.length > 0 && <EvidenceList title="Archive entries" items={data.archiveMembers} render={(member) => <li key={member.id}>
          <code data-l10n="off">{member.path}</code>
          <small>{member.isDirectory ? "Directory" : bytes(member.uncompressedSize)}{member.unsafePath && <> · <span>Unsafe archive path</span></>}</small>
        </li>} />}
        {a.mediaType === "Archive" && !data.archiveMembers.length && <p>No archive inventory was recorded.</p>}
        {data.duplicates.length > 0 && <EvidenceList title="Exact duplicate locations" items={data.duplicates} render={(copy) => <li key={copy.id}>
          <a data-l10n="off" href={href("Library", "files", copy.id)}>{copy.relativePath}</a>
          <small>{copy.libraryId && <><span data-l10n="off">{copy.libraryId === data.library.id ? data.library.name : libraryNames.get(copy.libraryId) ?? copy.libraryId}</span> · </>}
            <span>{copy.state}</span> · {bytes(copy.size)}</small>
        </li>} />}
        {!sha256 && <p>Exact duplicates require a recorded SHA-256 hash.</p>}
      </DetailSection>
      {data.findings.length > 0 && (
        <DetailSection title="Needs attention">
          {data.findings.map((f) => (
            <div className="detail-row" key={f.id}>
              <span>
                <b>{f.category}</b>
                <small>{f.message}</small>
              </span>
            </div>
          ))}
        </DetailSection>
      )}
      <details>
        <summary>Technical details</summary>
        <div className="technical">
          <h4>Why Ludarium thinks this</h4>
          {data.evidence.map((e, i) => (
            <div className="detail-row" key={i}>
              <span>
                <b>{e.kind}</b>
                <small data-l10n="off">{`${e.value} · ${e.source} · ${e.confidence}`}</small>
              </span>
            </div>
          ))}
        </div>
      </details>
    </Overlay>
  );
}
function EvidenceList<T>({ title, items, render }: { title: string; items: T[]; render: (item: T) => React.ReactNode }) {
  const [page, setPage] = useState(1);
  const pageSize = 25;
  const visible = items.slice((page - 1) * pageSize, page * pageSize);
  return <details className="artifact-evidence" open={items.length <= 6}>
    <summary><span>{title}</span> ({formatNumber(items.length)})</summary>
    <ul>{visible.map(render)}</ul>
    {items.length > pageSize && <Pager data={{ items: visible, total: items.length, pageNumber: page, pageSize }} page={page} setPage={setPage} />}
  </details>;
}
function Pager<T>({
  data,
  page,
  setPage,
}: {
  data: Page<T>;
  page: number;
  setPage: (n: number) => void;
}) {
  return (
    <div className="pager">
      <button disabled={page === 1} onClick={() => setPage(page - 1)}>
        Previous
      </button>
      <span>{`Page ${data.pageNumber} of ${Math.ceil(data.total / data.pageSize)}`}</span>
      <button
        disabled={page * data.pageSize >= data.total}
        onClick={() => setPage(page + 1)}
      >
        Next
      </button>
    </div>
  );
}
