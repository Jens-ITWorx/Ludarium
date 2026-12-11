import { Suspense, useEffect, useRef, useState } from "react";
import { countOf, formatDate, formatNumber, plural } from "../../i18n/format";
import { api, bytes, platformName } from "../../api/client";
import type {
  BrowserPlayCapability,
  BrowserPlaySession,
  Game,
  Library,
  PlatformSummary,
  PlayabilitySummary,
  RecentlyPlayedGame,
  Scan,
  Status,
  StorageData,
  NativeRemotePlayCapability,
  NativeRemotePlayerSession,
  WishlistItem,
  WishlistSummary,
} from "../../api/types";
import { href } from "../../app/routes";
import { Icon } from "../../components/Icon";
import { ArchivePipeline } from "../../components/ArchivePipeline";
import { ArtworkPreview } from "../../components/ArtworkPreview";
import { PlatformVisual } from "../../components/PlatformVisual";
import { ArchiveAtlas } from "./ArchiveAtlas";
import { Loading, Overlay, Skeleton } from "../../components/Overlay";
import { BrowserPlayer, NativeRemotePlayer } from "../library/players";
import { endNativeSession, fetchNativeCapabilities, nativePlayers, startNativeSession } from "../../api/nativePlayers";

type SystemMetrics = {
  review: { groups: number; items: number; estimatedBytes: number };
  artwork: { needingReview: number; averageQuality: number };
};

export function attentionHeadline(value: unknown) {
  const count = Number(value) || 0;
  return `${countOf(count, "item needs", "items need")} attention`;
}

export function lastPlayedLabel(value: string, now = Date.now()) {
  const elapsed = Math.max(0, now - new Date(value).getTime());
  const minutes = Math.floor(elapsed / 60_000);
  if (minutes < 5) return "Just played";
  if (minutes < 60) return `${minutes} minutes ago`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours} ${hours === 1 ? "hour" : "hours"} ago`;
  const days = Math.floor(hours / 24);
  if (days < 14) return `${days} ${days === 1 ? "day" : "days"} ago`;
  return formatDate(value);
}

export function Home({
  status,
  refresh,
  statusError = "",
}: {
  status: Status | null;
  refresh: () => void;
  /** Why the archive status could not be read, when it could not. */
  statusError?: string;
}) {
  const [scans, setScans] = useState<Scan[]>([]);
  const [platforms, setPlatforms] = useState<PlatformSummary[]>([]);
  const [storage, setStorage] = useState<StorageData | null>(null);
  const [wishlist, setWishlist] = useState<WishlistItem[]>([]);
  const [wishlistSummary, setWishlistSummary] = useState<WishlistSummary | null>(null);
  const [recentlyPlayed, setRecentlyPlayed] = useState<RecentlyPlayedGame[]>([]);
  const [recentlyAdded, setRecentlyAdded] = useState<Game[]>([]);
  // A shelf of covers shows only games that have one; a letter tile beside real art looks broken.
  const [coverless, setCoverless] = useState<ReadonlySet<string>>(new Set());
  // Whether the recent games have answered, apart from the slower sections, so Home can hold the
  // place for play instead of showing the archive hero first and jumping when they arrive.
  const [recentLoaded, setRecentLoaded] = useState(false);
  const [browserCapabilities, setBrowserCapabilities] = useState<Map<string, BrowserPlayCapability>>(new Map());
  // Every native player, not only Eden: Recently Played used to be unable to resume a Dolphin title.
  const [nativeCapabilities, setNativeCapabilities] = useState<Map<string, NativeRemotePlayCapability>>(new Map());
  const [browserSession, setBrowserSession] = useState<{ game: Game; session: BrowserPlaySession } | null>(null);
  const [nativeSession, setNativeSession] = useState<{ game: Game; session: NativeRemotePlayerSession; capability: NativeRemotePlayCapability } | null>(null);
  const [launchingId, setLaunchingId] = useState<string | null>(null);
  const [launchMessage, setLaunchMessage] = useState("");
  const [launchFailureId, setLaunchFailureId] = useState<string | null>(null);
  const launchTrigger = useRef<HTMLElement | null>(null);
  const browserSessionRef = useRef(browserSession);
  const nativeSessionRef = useRef(nativeSession);
  const [staleRoots, setStaleRoots] = useState<Library[]>([]);
  const [metrics, setMetrics] = useState<SystemMetrics | null>(null);
  const [playability, setPlayability] = useState<PlayabilitySummary | null>(null);
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState("");
  // The shelves below the hero load on their own; until they answer they are neither empty nor full.
  const [sectionsLoaded, setSectionsLoaded] = useState(false);
  const [sectionsFailed, setSectionsFailed] = useState(false);
  const [sectionsVersion, setSectionsVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    const request = { signal: controller.signal };
    void Promise.allSettled([
      api<Scan[]>("/scans", request), api<StorageData>("/system/storage", request),
      api<{ items: WishlistItem[] }>("/wishlist?sort=release&page=1&pageSize=3", request), api<WishlistSummary>("/wishlist/summary", request), api<Library[]>("/libraries", request),
      Promise.resolve().then(() => api<SystemMetrics>("/system/metrics", request)),
      Promise.resolve().then(() => api<PlayabilitySummary>("/system/playability", request)),
    ]).then(([scansResult, storageResult, wishesResult, summaryResult, librariesResult, metricsResult, playabilityResult]) => {
      if (controller.signal.aborted) return;
      setSectionsLoaded(true);
      // Every shelf failing at once means the server is unreachable, not that the archive is empty.
      setSectionsFailed([scansResult, storageResult, wishesResult, librariesResult].every((result) => result.status === "rejected"));
      if (scansResult.status === "fulfilled") setScans(scansResult.value);
      if (storageResult.status === "fulfilled") setStorage(storageResult.value);
      if (wishesResult.status === "fulfilled") setWishlist(wishesResult.value.items);
      if (summaryResult.status === "fulfilled") setWishlistSummary(summaryResult.value);
      if (librariesResult.status === "fulfilled") setStaleRoots(librariesResult.value.filter((library) => library.enabled && library.hasEntries === false));
      if (metricsResult.status === "fulfilled" && metricsResult.value?.review && metricsResult.value?.artwork)
        setMetrics(metricsResult.value);
      if (playabilityResult.status === "fulfilled" && typeof playabilityResult.value.ready === "number" && typeof playabilityResult.value.supported === "number")
        setPlayability(playabilityResult.value);
    });
    return () => controller.abort();
  }, [status?.activeScans, sectionsVersion]);
  useEffect(() => {
    const controller = new AbortController();
    const request = { signal: controller.signal };
    // The recent games and what can start them are asked for on their own, so play appears as soon
    // as they answer instead of after the storage overview and every other section. The shelves under
    // them come in the same answer, so they do not arrive later and push the page down.
    void Promise.allSettled([
      api<RecentlyPlayedGame[]>("/games/recently-played?limit=6", request),
      Promise.resolve().then(() => api<{ items: Game[] }>("/games?sort=recent&page=1&pageSize=24", request)),
      Promise.resolve().then(() => api<PlatformSummary[]>("/platforms", request)),
    ]).then(([recentResult, addedResult, platformsResult]) => {
      if (controller.signal.aborted) return;
      setRecentLoaded(true);
      if (addedResult.status === "fulfilled" && Array.isArray(addedResult.value?.items)) setRecentlyAdded(addedResult.value.items);
      if (platformsResult.status === "fulfilled" && Array.isArray(platformsResult.value)) setPlatforms(platformsResult.value);
      if (recentResult.status === "fulfilled") {
        setRecentlyPlayed(recentResult.value);
        const ids = recentResult.value.map(({ game }) => game.id).join(",");
        if (ids) void Promise.allSettled([
          api<BrowserPlayCapability[]>(`/games/play-capabilities?ids=${ids}`, request),
          ...nativePlayers.map((player) => fetchNativeCapabilities(player.key, ids, request)),
        ]).then(([browserResult, ...nativeResults]) => {
          if (controller.signal.aborted) return;
          setBrowserCapabilities(new Map(browserResult.status === "fulfilled" ? browserResult.value.map((item) => [item.gameId, item]) : []));
          const native = new Map<string, NativeRemotePlayCapability>();
          for (const result of nativeResults)
            if (result.status === "fulfilled")
              // A game belongs to one player, so only its own player ever reports it available.
              for (const capability of result.value)
                if (capability.available || !native.has(capability.gameId)) native.set(capability.gameId, capability);
          setNativeCapabilities(native);
        });
      }
    });
    return () => controller.abort();
  }, [sectionsVersion]);
  useEffect(() => { browserSessionRef.current = browserSession; }, [browserSession]);
  useEffect(() => { nativeSessionRef.current = nativeSession; }, [nativeSession]);
  useEffect(() => () => {
    const browser = browserSessionRef.current;
    const remote = nativeSessionRef.current;
    if (browser) void api(`/play-sessions/${browser.session.id}`, { method: "DELETE" }).catch(() => undefined);
    if (remote) void endNativeSession(remote.session.player, remote.session.id).catch(() => undefined);
  }, []);
  const active = scans.find((s) =>
    ["Discovering", "Processing", "Paused"].includes(s.state),
  );
  const last = scans.find((s) => s.state === "Completed");
  const lastScanAt = status?.lastIncrementalScanAt || status?.lastFullScanAt || last?.finishedAt;
  const scanAgeDays = lastScanAt
    ? Math.max(0, Math.floor((Date.now() - new Date(lastScanAt).getTime()) / 86_400_000))
    : null;
  async function scanAll() {
    setBusy(true);
    setMessage("");
    try {
      const libs = await api<Library[]>("/libraries");
      await Promise.all(
        libs
          .filter((l) => l.enabled && l.isAvailable && l.hasEntries !== false)
          .map((l) =>
            api(`/libraries/${l.id}/scans`, {
              method: "POST",
              headers: { "Idempotency-Key": `home-${l.id}-${Date.now()}` },
              body: JSON.stringify({ mode: "Quick" }),
            }),
          ),
      );
      setMessage("Quick scans started for non-empty available libraries.");
      refresh();
    } catch (e) {
      setMessage(e instanceof Error ? e.message : "Could not start scans");
    } finally {
      setBusy(false);
    }
  }
  async function playRecent(game: Game, source: HTMLElement) {
    const browser = browserCapabilities.get(game.id);
    const remote = nativeCapabilities.get(game.id);
    if (!browser?.available && !remote?.available) return;
    setLaunchingId(game.id);
    setLaunchMessage("");
    setLaunchFailureId(null);
    launchTrigger.current = source;
    try {
      if (browser?.available) {
        const session = await api<BrowserPlaySession>(`/games/${game.id}/play-sessions`, { method: "POST" });
        setBrowserSession({ game, session });
      } else if (remote?.available && remote.player) {
        const session = await startNativeSession(remote.player, game.id);
        setNativeSession({ game, session, capability: remote });
      }
    } catch (error) {
      setLaunchMessage(error instanceof Error ? error.message : "The game could not be started.");
      setLaunchFailureId(game.id);
    } finally {
      setLaunchingId(null);
    }
  }
  async function exitBrowserPlayer() {
    if (!browserSession) return;
    await api(`/play-sessions/${browserSession.session.id}`, { method: "DELETE" }).catch(() => undefined);
    setBrowserSession(null);
    launchTrigger.current?.focus();
  }
  async function exitNativePlayer() {
    if (!nativeSession) return;
    await endNativeSession(nativeSession.session.player, nativeSession.session.id).catch(() => undefined);
    setNativeSession(null);
    launchTrigger.current?.focus();
  }
  const reviewRecords = Math.max(Number(status?.openReviewRecords ?? status?.openReviews ?? 0), Number(metrics?.review.items || 0));
  const artworkQueue = Math.max(Number(status?.artworkNeedingReview || 0), Number(metrics?.artwork.needingReview || 0));
  const blockedGames = Number(playability?.blocked || 0);
  const missingFiles = Number(status?.missingArtifacts || 0);
  const rootProblems = Math.max(Number(status?.rootsRequiringAttention || 0), staleRoots.length);
  const hashesMissing = status !== null && status.presentArtifacts > status.hashedArtifacts;
  const unhashedFiles = status ? status.presentArtifacts - status.hashedArtifacts : 0;
  const scanRefreshDue = scanAgeDays !== null && scanAgeDays >= 14;
  const attentionItems = reviewRecords + artworkQueue + missingFiles + blockedGames;
  const needs = attentionItems > 0 || rootProblems > 0 || hashesMissing || scanRefreshDue;
  // A fresh install has nothing to scan. Reporting that the archive "looks good" and offering a scan
  // that silently does nothing left the one thing a new operator has to do unsaid.
  const noLibraries = status !== null && !status.libraries;
  const needsLabel = attentionHeadline(attentionItems + rootProblems + Number(hashesMissing) + Number(scanRefreshDue));
  const critical = Number(status?.criticalFindings || 0);
  // Home is where a game is started. With something to resume, that comes first and the archive
  // status becomes one compact row under it; the full archive hero stays for a library with no play
  // history yet, where the next step really is upkeep.
  const playPending = !recentLoaded && !noLibraries;
  const playFirst = !noLibraries && (recentlyPlayed.length > 0 || playPending);
  const StatusHeading = playFirst ? "h2" : "h1";
  const platformsBySize = [...platforms].sort((a, b) => b.games - a.games);
  function recentCard({ game, state }: RecentlyPlayedGame, lead = false) {
    const browser = browserCapabilities.get(game.id);
    const remote = nativeCapabilities.get(game.id);
    const playable = Boolean(browser?.available || remote?.available);
    const restores = browser?.available ? browser.automaticRestore : remote?.automaticRestore;
    const playLabel = restores ? "Resume" : "Play";
    const coverPlatform = browser?.available
      ? browser.platform
      : remote?.available
        ? remote.platform
        : browser?.platform ?? remote?.platform;
    const completion = state.completionPercent == null ? null : Math.max(0, Math.min(100, state.completionPercent));
    return <article key={game.id} className={lead ? "home-play-lead" : undefined}>
      <ArtworkPreview gameId={game.id} title={game.title} platform={coverPlatform} className="home-recent-cover" backdrop={lead} />
      <span className="home-recent-copy">
        {lead && coverPlatform && <small className="home-play-platform">{platformName(coverPlatform)}</small>}
        {/* The title is the way to the details, so the card needs no second control
            pointing at the same place — and the name gets that room back instead of
            being truncated to "Ludarium Ma…". */}
        <a href={`${href("Library", "games")}&id=${game.id}`}
          aria-label={`Open details for ${game.title}`}><b data-l10n="off">{game.title}</b></a>
        <small><span>{state.lastPlayedAt ? lastPlayedLabel(state.lastPlayedAt) : "Played recently"}</span> · <span>{countOf(state.playCount, "session", "sessions")}</span></small>
        {completion !== null && <span className="home-completion">
          <progress max={100} value={completion} aria-label="Game completion" />
          <small aria-hidden="true">{formatNumber(completion / 100, { style: "percent" })}</small>
        </span>}
      </span>
      <span className="home-recent-actions">
        {playable && <button className={lead ? "primary" : "primary compact"} disabled={launchingId === game.id} onClick={(event) => void playRecent(game, event.currentTarget)}>{launchingId === game.id ? "Starting…" : playLabel}</button>}
      </span>
    </article>;
  }
  const launchFailure = launchMessage && <p className="notice error" role="alert">{launchMessage} <a href={launchFailureId ? `${href("Library", "games")}&id=${launchFailureId}` : href("Library", "games")}>Open details</a></p>;
  return (
    <>
      {browserSession && <Overlay title={browserSession.game.title} localizeTitle={false} onClose={() => void exitBrowserPlayer()} returnFocus={launchTrigger.current}>
        <Suspense fallback={<Loading />}><BrowserPlayer game={browserSession.game} session={browserSession.session} onExit={() => void exitBrowserPlayer()} /></Suspense>
      </Overlay>}
      {nativeSession && <Suspense fallback={<Loading />}><NativeRemotePlayer
        game={nativeSession.game}
        session={nativeSession.session}
        savestates={nativeSession.capability.supportsSavestates}
        vaultBacked={nativeSession.capability.automaticRestore}
        onExit={() => void exitNativePlayer()}
      /></Suspense>}
      {playPending && (
        <section className="section home-play" aria-busy="true" aria-label="Loading recent games">
          <div className="home-play-lead home-play-placeholder" aria-hidden="true"><i /><span><i /><i /></span></div>
        </section>
      )}
      {playFirst && !playPending && (
        <section className="section home-play" aria-labelledby="home-play-title">
          <div className="section-heading">
            <div>
              <h1 id="home-play-title">Jump back in</h1>
            </div>
            {playability && playability.ready > 0 && <a href={`${href("Library", "games")}&playable=true`}>
              {countOf(playability.ready, "game ready to play", "games ready to play")}
            </a>}
          </div>
          {recentCard(recentlyPlayed[0], true)}
          {recentlyPlayed.length > 1 && <div className="home-recent-list">
            {recentlyPlayed.slice(1).map((entry) => recentCard(entry))}
          </div>}
          {launchFailure}
        </section>
      )}
      {recentlyAdded.some((game) => !coverless.has(game.id)) && (
        <section className="section home-shelf" aria-labelledby="home-added-title">
          <div className="section-heading">
            <h2 id="home-added-title">Recently added</h2>
            <a href={href("Library", "games")}>Open library</a>
          </div>
          <ul className="home-shelf-row">
            {recentlyAdded.filter((game) => !coverless.has(game.id)).slice(0, 12).map((game) => <li key={game.id}>
              <a href={`${href("Library", "games")}&id=${game.id}`} aria-label={game.title}>
                <ArtworkPreview gameId={game.id} title={game.title} className="home-shelf-cover" eager
                  onMissing={() => setCoverless((current) => new Set(current).add(game.id))} />
                <span data-l10n="off">{game.title}</span>
              </a>
            </li>)}
          </ul>
        </section>
      )}
      {platforms.length > 0 && (
        <section className="section home-shelf" aria-labelledby="home-platforms-title">
          <div className="section-heading">
            <h2 id="home-platforms-title">Platforms</h2>
            <a href={href("Library", "platforms")}>All platforms</a>
          </div>
          <ul className="home-platform-row">
            {platformsBySize.map((entry) => <li key={entry.platform}>
              <a href={`${href("Library", "games")}&platform=${encodeURIComponent(entry.platform)}`}>
                <PlatformVisual platform={entry.platform} compact />
                <span className="home-platform-caption">
                  <b>{platformName(entry.platform)}</b>
                  <small>{countOf(entry.games, "game", "games")}</small>
                </span>
                <span className="home-platform-volume" aria-hidden="true"><i style={{ width: `${100 * entry.games / Math.max(1, platformsBySize[0].games)}%` }} /></span>
              </a>
            </li>)}
          </ul>
        </section>
      )}
      <section className={`home-status${playFirst ? " is-compact" : ""}`}>
        <div className="home-status-copy">
          {/* Until the status arrives nothing is known: claiming the archive "looks good" and
              offering a scan before then was a verdict reached without evidence. */}
          <StatusHeading>
            {!status
              ? statusError ? "Archive status is unavailable" : "Checking your archive…"
              : noLibraries
              ? "Add your first library"
              : active
                ? "Your archive is being updated"
                : critical
                  ? "Start with the most important fixes"
                    : needs
                    ? "Review your archive at your pace"
                    : "Your archive looks good"}
          </StatusHeading>
          {!status ? (
            statusError
              ? <p>Ludarium could not read the latest archive status. Your libraries and catalog are unaffected.</p>
              : <div className="home-status-skeleton skeleton-lines" role="status" aria-label="Loading archive status"><i /><i /></div>
          ) : <p>
            {noLibraries
              ? "Point Ludarium at a folder of games. It is mounted read-only, inventoried in place, and nothing in it is ever renamed, moved or changed."
              : active
                ? "A scan is updating your collection now."
                : staleRoots.length
                  ? `${staleRoots.map((root) => root.name).join(" and ")} ${staleRoots.length === 1 ? "is" : "are"} empty; retained catalog data is historical until the source returns.`
                : scanAgeDays !== null && scanAgeDays >= 7
                  ? `Your libraries are online. The last scan was ${scanAgeDays} days ago.`
                  : "Your libraries are online and ready."}
          </p>}
          {needs && (
            <div className="home-status-summary" aria-label={needsLabel}>
              <span><b>{formatNumber(critical)}</b> {plural(critical, "critical item", "critical items")}</span>
              <span><b>{formatNumber(reviewRecords)}</b> {plural(reviewRecords, "review record", "review records")}</span>
              {artworkQueue > 0 && <span><b>{formatNumber(artworkQueue)}</b> {plural(artworkQueue, "cover to review", "covers to review")}</span>}
              {blockedGames > 0 && <span><b>{formatNumber(blockedGames)}</b> {plural(blockedGames, "game missing a playable copy", "games missing a playable copy")}</span>}
              {hashesMissing && <span><b>{formatNumber(unhashedFiles)}</b> {plural(unhashedFiles, "file without SHA-256", "files without SHA-256")}</span>}
            </div>
          )}
        </div>
        {!playFirst && <ArchiveScene active={!!active} needsAttention={needs} libraries={status?.libraries || 0} />}
        {!status ? (
          statusError
            ? <button className="primary" onClick={refresh}><Icon name="scan" />Try again</button>
            : <button className="primary" disabled aria-disabled="true"><Icon name="scan" />Scan libraries</button>
        ) : noLibraries ? (
          <a className="primary button" href={href("Settings", "libraries")}>
            <Icon name="settings" />
            Add a library
          </a>
        ) : active ? (
          <a className="primary button" href={href("Activity", "scans")}>
            <Icon name="activity" />
            View active scan
          </a>
        ) : (
          <button className="primary" onClick={needs ? () => {
            location.hash = blockedGames
              ? href("Settings", "repair")
              : reviewRecords || missingFiles
              ? href("Attention", "decisions")
              : rootProblems
                ? href("Settings", "libraries")
                : artworkQueue
                  ? href("Library", "games")
                  : href("Activity", "scans");
          } : scanAll} disabled={busy}>
            <Icon name={needs ? "attention" : "scan"} />
            {busy ? "Starting…" : needs ? "Review priorities" : "Scan libraries"}
          </button>
        )}
      </section>
      {message && (
        <p className="notice" role="status">
          {message}
        </p>
      )}
      {sectionsFailed && <div className="operation-load-warning" role="alert">
        <span><strong>Some Home sections couldn’t be loaded.</strong> Your archive is unaffected; the status above is current.</span>
        <button className="secondary compact" onClick={() => { setSectionsFailed(false); setSectionsVersion((value) => value + 1); }}>Try again</button>
      </div>}
      {noLibraries && (
        <section className="section home-first-run" aria-labelledby="home-first-run-title">
          <div className="section-heading">
            <div>
              <h2 id="home-first-run-title">Three steps to a working library</h2>
              <p>Ludarium never writes to your game folders. Everything it derives lives in its own storage.</p>
            </div>
          </div>
          <ArchivePipeline compact label="Add a read-only source, discover and identify its contents, then play qualified records or review uncertainty" />
          <ol className="first-run-steps">
            <li>
              <b>Add a library</b>
              <small>Choose the folder that holds your games. Ludarium mounts it read-only.</small>
              <a className="button primary compact" href={href("Settings", "libraries")}>Open Libraries</a>
            </li>
            <li>
              <b>Run a scan</b>
              <small>Files are identified from their own headers, with the evidence kept per file.</small>
              <a className="button secondary compact" href={href("Activity", "scans")}>Open Activity</a>
            </li>
            <li>
              <b>Play or review</b>
              <small>Qualified games gain a play action; anything uncertain becomes a reviewable decision.</small>
              <a className="button secondary compact" href={href("Library", "games")}>Open Library</a>
            </li>
          </ol>
        </section>
      )}
      <section className={`metric-grid ${status ? "" : "is-loading"}`} aria-label="Archive summary" aria-busy={!status}>
        <Metric
          label="Games"
          value={formatNumber(status?.games) || "—"}
          detail={playability ? `${formatNumber(playability.ready)} of ${formatNumber(playability.supported)} supported games have a playable copy` : status ? countOf(status.releases || 0, "stored version", "stored versions") : "Counting stored versions…"}
          href={href("Library", "games")}
        />
        <Metric
          label="Storage used"
          value={status ? bytes(status.totalBytes) : "—"}
          detail={status ? countOf(status.libraries || 0, "read-only library", "read-only libraries") : "Checking libraries…"}
          href={href("Library", "platforms")}
        />
        {/* The headline counted decisions while the line under it advertised critical findings, so
            an archive with none of the first and two of the second read as "Needs attention 0".
            Each number now says which queue it belongs to, as the status panel above already does. */}
        <Metric
          label="Review records"
          value={status || metrics ? formatNumber(reviewRecords) : "—"}
          detail={
            !status && !metrics
              ? "Checking review records…"
              : status?.criticalFindings
              ? `${status.criticalFindings} critical ${status.criticalFindings === 1 ? "finding" : "findings"}`
              : metrics?.review.groups
                ? countOf(metrics.review.groups, "grouped cause", "grouped causes")
                : "Prioritized inbox"
          }
          href={href("Attention", "decisions")}
        />
        <Metric
          label="Last scan"
          value={active ? "In progress" : lastScanAt ? "Complete" : !status ? "—" : status.catalogImportedWithoutScan ? "Imported" : "Not run"}
          detail={
            !status && !active
              ? "Checking scan history…"
              : active
              ? countOf(active.itemsCompleted, "file checked", "files checked")
              : lastScanAt
                ? `Finished ${formatDate(lastScanAt)}`
                : status?.catalogImportedWithoutScan
                  ? "Catalog data predates scan history"
                  : "Start with a quick scan"
          }
          href={href("Activity", "scans")}
        />
      </section>
      {!playFirst && recentlyPlayed.length > 0 && (
        <section className="section home-recent" aria-labelledby="home-recent-title">
          <div className="section-heading">
            <div>
              <h2 id="home-recent-title">Recently played</h2>
              <p>Your latest sessions, with personal progress kept in Ludarium.</p>
            </div>
            <a href={href("Library", "games")}>Open library</a>
          </div>
          <div className="home-recent-list">
            {recentlyPlayed.map((entry) => recentCard(entry))}
          </div>
          {launchFailure}
        </section>
      )}
      <section className="home-columns">
        <div className="section">
          <div className="section-heading">
            <div>
              <h2>{needs || !status ? "What needs your attention" : "Nothing urgent"}</h2>
              <p>
                {!status
                  ? "Checking what needs you…"
                  : needs
                  ? "Start with decisions that have the biggest effect on your archive."
                  : "Unknown files stay visible without being treated as damage."}
              </p>
            </div>
            <a href={href("Attention", "decisions")}>Open Attention</a>
          </div>
          <div className="calm-list">
            {status?.missingArtifacts ? (
              <Row
                title="Files no longer found"
                detail={`${countOf(status.missingArtifacts, "file was", "files were")} present before`}
                tone="warn"
                href={href("Attention", "incomplete")}
              />
            ) : null}
            {reviewRecords ? (
              <Row
                title={reviewRecords === 1 ? "One review record is waiting" : "Review records are waiting"}
                detail={metrics?.review.groups
                  ? `${countOf(reviewRecords, "review record", "review records")} in ${countOf(metrics.review.groups, "grouped cause", "grouped causes")}`
                  : `${countOf(reviewRecords, "review record", "review records")} waiting in Attention`}
                tone="info"
                href={href("Attention", "decisions")}
              />
            ) : status ? (
              <Row
                title="No decisions waiting"
                detail="Ludarium has no unresolved operator decisions"
                tone="good"
                href={href("Attention", "decisions")}
              />
            ) : null}
            {artworkQueue > 0 && <Row title="Cover artwork needs review" detail={`${countOf(artworkQueue, "selected cover needs", "selected covers need")} a quality decision`} tone="info" href={href("Settings", "artwork")} />}
            {blockedGames > 0 && <Row title="Games need a playable source" detail={`${formatNumber(blockedGames)} of ${formatNumber(playability?.supported)} supported games do not have one present, accepted source file`} tone="warn" href={href("Settings", "repair")} />}
            {hashesMissing && <Row title="Integrity baseline is incomplete" detail={`${countOf(unhashedFiles, "present file does", "present files do")} not have a SHA-256 identity yet`} tone="warn" href={href("Activity", "scans")} />}
            {rootProblems > 0 && <Row title="A source needs verification" detail={`${formatNumber(rootProblems)} read-only ${rootProblems === 1 ? "source is" : "sources are"} empty, offline or awaiting a safety check`} tone="warn" href={href("Settings", "libraries")} />}
            {!status && <div className="calm-row-skeleton skeleton-lines" role="status" aria-label="Loading attention summary"><i /><i /><i /></div>}
          </div>
          {status && (status.confidencePercent != null || status.unknownArtifacts > 0 || status.duplicateBytes > 0) && (
            <div className="home-evidence-strip" aria-label="Archive evidence">
              {status.confidencePercent != null && <a href={href("Library", "files")}>
                <small>Verified content</small><b>{`${formatNumber(Math.round(status.confidencePercent * 10) / 10)}%`}</b>
              </a>}
              <a href={href("Attention", "unknown")}>
                <small>Unknown content</small><b>{countOf(status.unknownArtifacts || 0, "file", "files")}</b>
              </a>
              <a href={href("Attention", "duplicates")}>
                <small>Duplicate storage</small><b>{status.duplicateBytes ? bytes(status.duplicateBytes) : "None found"}</b>
              </a>
            </div>
          )}
        </div>
        <div className="section home-atlas-section">
          <div className="section-heading">
            <div>
              <h2>Collection at a glance</h2>
              <p>Explore how every stored byte is distributed across your platform shelves.</p>
            </div>
            <a href={href("Library", "platforms")}>Open platform overview</a>
          </div>
          {sectionsLoaded ? <ArchiveAtlas platforms={platforms} storage={storage} /> : <Skeleton variant="cards" count={2} label="Loading collection overview…" />}
        </div>
      </section>
      <section className="section home-wishlist" aria-labelledby="home-wishlist-title">
        <div className="section-heading">
          <div>
            <h2 id="home-wishlist-title">Your wishlist</h2>
            <p>{wishlistSummary?.upcoming ? `${wishlistSummary.upcoming} upcoming ${wishlistSummary.upcoming === 1 ? "release" : "releases"}` : "Keep future games, editions and price targets in one place."}</p>
          </div>
          <a href={href("Wishlist", "all")}>Open wishlist</a>
        </div>
        {!sectionsLoaded ? <div className="skeleton-lines" role="status"><span className="visually-hidden">Loading wishlist…</span><i /><i /></div> : wishlist.length ? <div className="home-wishlist-list">
          {wishlist.map((item) => <a href={href("Wishlist", "all")} key={item.id}>
            <span aria-hidden="true">♥</span>
            <span><b data-l10n="off">{item.title}</b><small data-l10n="off">{[platformName(item.platform), item.releaseDate ? formatDate(item.releaseDate) : null].filter(Boolean).join(" · ")}</small></span>
            <em>{item.priority}</em>
          </a>)}
        </div> : <div className="home-wishlist-empty"><span aria-hidden="true">♡</span><p><b>Nothing saved yet</b><small>Add a game manually or from your library details.</small></p><a className="secondary button" href={href("Wishlist", "all")}>Start a wishlist</a></div>}
      </section>
    </>
  );
}
function ArchiveScene({
  active,
  needsAttention,
  libraries,
}: {
  active: boolean;
  needsAttention: boolean;
  libraries: number;
}) {
  return (
    <div className={`archive-scene ${active ? "scanning" : ""}`} role="img" aria-label={`${libraries} protected library roots connected to the Ludarium catalog`}>
      <span className="archive-orbit orbit-one" />
      <span className="archive-orbit orbit-two" />
      <span className="archive-core"><i>L</i><small>CATALOG</small></span>
      {[0, 1, 2].map((root) => (
        <span className={`archive-root root-${root + 1}`} key={root}>
          <i />
          <small>ROOT {root + 1}</small>
        </span>
      ))}
      <span className={`archive-signal ${needsAttention ? "warn" : "good"}`} />
    </div>
  );
}
function Metric({
  label,
  value,
  detail,
  href: url,
}: {
  label: string;
  value: string;
  detail: string;
  href: string;
}) {
  return (
    <a className="metric" href={url}>
      <span>{label}</span>
      <strong>{value}</strong>
      <small>{detail}</small>
    </a>
  );
}
function Row({
  title,
  detail,
  tone,
  href: url,
}: {
  title: string;
  detail: string;
  tone: string;
  /** The filtered view that shows exactly these items. */
  href: string;
}) {
  return (
    <a className="calm-row" href={url}>
      <i className={tone} aria-hidden="true" />
      <span>
        <b>{title}</b>
        <small>{detail}</small>
      </span>
      <span aria-hidden="true">›</span>
    </a>
  );
}
