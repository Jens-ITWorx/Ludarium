import { useEffect, useState } from "react";
import { api, apiDownload, bytes } from "../../api/client";
import type { BackgroundJob, Library, LibraryHealth, Scan, Snapshot, Status } from "../../api/types";
import { Empty, LoadFailure, Loading } from "../../components/Overlay";
import { ArchivePipeline } from "../../components/ArchivePipeline";
const tabs = [
  ["scans", "Scans"],
  ["history", "History"],
  ["snapshots", "Snapshots"],
  ["exports", "Exports"],
];
export function Activity({ section }: { section: string }) {
  const view = tabs.some((x) => x[0] === section) ? section : "scans";
  return (
    <>
      <header className="page-heading">
        <div>
          <h1>Activity</h1>
          <p>
            Start safe scans and follow what changed without needing to
            understand internal jobs.
          </p>
        </div>
      </header>
      <nav className="tabs" aria-label="Activity views">
        {tabs.map(([id, label]) => (
          <a
            className={view === id ? "active" : ""}
            aria-current={view === id ? "page" : undefined}
            href={`#Activity?view=${id}`}
            key={id}
          >
            {label}
          </a>
        ))}
      </nav>
      {view === "scans" ? (
        <Scans />
      ) : view === "history" ? (
        <History />
      ) : view === "snapshots" ? (
        <Snapshots />
      ) : (
        <Exports />
      )}
    </>
  );
}
function Scans() {
  const [scans, setScans] = useState<Scan[] | null>(null);
  const [libraries, setLibraries] = useState<Library[]>([]);
  const [libraryHealth, setLibraryHealth] = useState<LibraryHealth[]>([]);
  const [catalogStatus, setCatalogStatus] = useState<Status | null>(null);
  const [jobs, setJobs] = useState<BackgroundJob[]>([]);
  const [mode, setMode] = useState("Quick");
  const [error, setError] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [startingAll, setStartingAll] = useState(false);
  const [startingLibrary, setStartingLibrary] = useState<string | null>(null);
  const [activeAction, setActiveAction] = useState<string | null>(null);
  const [showAllJobs, setShowAllJobs] = useState(false);
  const load = async (signal?: AbortSignal) => {
    try {
      const [s, l, h, j, status] = await Promise.all([api<Scan[]>("/scans", { signal }), api<Library[]>("/libraries", { signal }), api<LibraryHealth[]>("/libraries/health", { signal }), api<BackgroundJob[]>("/jobs", { signal }), api<Status>("/system/status", { signal })]);
      if (!signal?.aborted) {
        setScans(s);
        setLibraries(l);
        setLibraryHealth(h);
        setJobs(j);
        setCatalogStatus(status);
        setLoadError("");
      }
    } catch (nextError) {
      if (!signal?.aborted) setLoadError(nextError instanceof Error ? nextError.message : "Activity could not be refreshed.");
    }
  };
  useEffect(() => {
    const controller = new AbortController();
    let timer = 0;
    const poll = async () => {
      await load(controller.signal);
      if (!controller.signal.aborted) timer = window.setTimeout(poll, 2000);
    };
    void poll();
    return () => { controller.abort(); window.clearTimeout(timer); };
  }, [reloadVersion]);
  async function startAll() {
    if (startingAll) return;
    setStartingAll(true);
    setError("");
    try {
      await Promise.all(
        libraries
          .filter((l) => l.enabled && l.isAvailable && l.hasEntries !== false)
          .map((l) =>
            api(`/libraries/${l.id}/scans`, {
              method: "POST",
              headers: { "Idempotency-Key": `activity-${l.id}-${Date.now()}` },
              body: JSON.stringify({ mode }),
            }),
          ),
      );
      await load();
    } catch (e) {
      setError(e instanceof Error ? e.message : "Could not start scan");
    } finally {
      setStartingAll(false);
    }
  }
  async function action(id: string, name: string) {
    const key = `scan-${id}-${name}`;
    if (activeAction) return;
    setActiveAction(key);
    setError("");
    try {
      await api(`/scans/${id}/${name}`, { method: "POST" });
      await load();
    } catch (nextError) {
      setError(nextError instanceof Error ? nextError.message : `Could not ${name} scan`);
    } finally {
      setActiveAction(null);
    }
  }
  async function jobAction(id: string, name: "cancel" | "retry") {
    const key = `job-${id}-${name}`;
    if (activeAction) return;
    setActiveAction(key);
    setError("");
    try {
      await api(`/jobs/${id}/${name}`, { method: "POST" });
      await load();
    } catch (nextError) {
      setError(nextError instanceof Error ? nextError.message : `Could not ${name} job`);
    } finally {
      setActiveAction(null);
    }
  }
  if (loadError && !scans) return <LoadFailure title="Activity couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!scans) return <Loading />;
  const activeJobs = jobs.filter((job) => ["Queued", "Leased", "Paused"].includes(job.state));
  const inactiveJobs = jobs.filter((job) => !["Queued", "Leased", "Paused"].includes(job.state));
  const visibleJobs = showAllJobs
    ? jobs
    : [...activeJobs, ...inactiveJobs].slice(0, Math.max(6, activeJobs.length));
  const staleAfter = 14 * 24 * 60 * 60 * 1000;
  const currentScan = scans.find((scan) => ["Discovering", "Processing", "Paused"].includes(scan.state));
  const pipelineState = currentScan?.state === "Paused" ? "paused" : currentScan ? "running" : scans.some((scan) => scan.state === "Failed") ? "warning" : scans.some((scan) => scan.state === "Completed") ? "complete" : "idle";
  const pipelineStage = currentScan?.stage?.toLowerCase().includes("hash") ? 2 : currentScan?.state === "Processing" ? 3 : currentScan ? 1 : pipelineState === "complete" ? 4 : 0;
  return (
    <>
      <section className="scan-launch">
        <div>
          <h2>Scan all libraries</h2>
          <p>
            {mode === "Quick"
              ? "Updates names, paths and file types. Best for everyday use."
              : mode === "Deep"
                ? "Adds hashes and deeper static inspection. Takes longer."
                : "Hashes files that still lack a cryptographic identity, then checks them for unexpected changes."}
          </p>
        </div>
        <select
          aria-label="Scan type"
          value={mode}
          onChange={(e) => setMode(e.target.value)}
        >
          <option value="Quick">Quick scan</option>
          <option value="Deep">Full scan</option>
          <option value="Integrity">Integrity check</option>
        </select>
        <button className="primary" disabled={startingAll || !libraries.some((library) => library.enabled && library.isAvailable && library.hasEntries !== false)} onClick={startAll}>
          {startingAll ? "Starting…" : "Start scan"}
        </button>
      </section>
      <section className="scan-story" aria-labelledby="scan-story-title">
        <div><span className="eyebrow">SAFE DISCOVERY</span><h2 id="scan-story-title">From source to playable record</h2><p>The source stays outside Ludarium’s writable space. Every step adds evidence without changing the original.</p></div>
        <ArchivePipeline state={pipelineState} activeStage={pipelineStage} />
      </section>
      {loadError && <div className="operation-load-warning" role="status"><span><strong>Live updates paused.</strong> {loadError}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Reconnect</button></div>}
      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
      <div className="library-scan-list">
        {libraries.map((l) => {
          const latest = scans.find((s) => s.libraryId === l.id);
          const indexedArtifacts = libraryHealth.find((item) => item.libraryId === l.id)?.artifacts ?? 0;
          const emptySource = l.hasEntries === false;
          return (
            <article key={l.id}>
              <span
                className={`library-state ${l.isAvailable && l.isReadOnly ? "good" : "warn"}`}
              />
              <div>
                <b>{l.name}</b>
                <small>
                  {emptySource
                    ? indexedArtifacts > 0
                      ? `Empty source · ${indexedArtifacts.toLocaleString()} indexed files protected`
                      : "Empty source · add content, then verify"
                    : l.isAvailable
                    ? l.isReadOnly
                      ? "Online · read-only"
                      : "Online · safety check needed"
                    : "Offline"}
                </small>
              </div>
              <span>
                {latest ? `${latest.mode} · ${latest.state}` : "Never scanned"}
              </span>
              <button
                disabled={!l.enabled || !l.isAvailable || emptySource || startingLibrary === l.id}
                title={emptySource ? "Add content to the source and verify it before scanning." : undefined}
                onClick={async () => {
                  setStartingLibrary(l.id);
                  setError("");
                  try { await api(`/libraries/${l.id}/scans`, {
                    method: "POST",
                    headers: {
                      "Idempotency-Key": `library-${l.id}-${Date.now()}`,
                    },
                    body: JSON.stringify({ mode }),
                  }); await load(); }
                  catch (nextError) { setError(nextError instanceof Error ? nextError.message : `Could not scan ${l.name}.`); }
                  finally { setStartingLibrary(null); }
                }}
              >
                {startingLibrary === l.id ? "Starting…" : `Scan ${l.name}`}
              </button>
            </article>
          );
        })}
      </div>
      {jobs.length > 0 && (
        <>
          <div className="section-heading compact-heading">
            <div>
              <h2>Background work</h2>
              <p>{activeJobs.length ? `${activeJobs.length} active · ${jobs.length} total` : `Latest automation · ${jobs.length} recorded`}</p>
            </div>
            {jobs.length > 6 && (
              <button className="secondary compact" onClick={() => setShowAllJobs((value) => !value)}>
                {showAllJobs ? "Show recent" : `Show all ${jobs.length}`}
              </button>
            )}
          </div>
          <div className="scan-cards">
            {visibleJobs.map((job) => (
              <article key={job.id}>
                <header>
                  <b>{job.kind === "ArtworkEnrichment" ? "Artwork enrichment" : job.kind === "MetadataEnrichment" ? "Metadata enrichment" : job.kind}</b>
                  <span className={`status-pill ${job.state === "Completed" ? "good" : ["Failed", "DeadLetter"].includes(job.state) ? "danger" : "info"}`}>{job.state === "Leased" ? "Running" : job.state}</span>
                </header>
                <p>{job.itemsCompleted.toLocaleString()} of {job.itemsTotal?.toLocaleString() ?? "pending"} items</p>
                <div className="progress"><i style={{ width: job.itemsTotal ? `${Math.min(100, job.itemsCompleted / job.itemsTotal * 100)}%` : "8%" }} /></div>
                <small>Attempt {job.attempts} of {job.maxAttempts} · {formatDuration(new Date(job.updatedAt).getTime() - new Date(job.createdAt).getTime())}{job.error ? ` · ${job.error}` : ""}</small>
                <div className="inline-actions">
                  {["Queued", "Leased", "Paused"].includes(job.state) && <button disabled={activeAction !== null} onClick={() => void jobAction(job.id, "cancel")}>{activeAction === `job-${job.id}-cancel` ? "Cancelling…" : "Cancel job"}</button>}
                  {["Failed", "DeadLetter", "Cancelled"].includes(job.state) && <button disabled={activeAction !== null} onClick={() => void jobAction(job.id, "retry")}>{activeAction === `job-${job.id}-retry` ? "Retrying…" : "Retry job"}</button>}
                </div>
              </article>
            ))}
          </div>
        </>
      )}
      <div className="section-heading compact-heading">
        <div>
          <h2>Recent scans</h2>
          <p>The latest runs stay concise here; use History for the full timeline.</p>
        </div>
        {scans.length > 8 && <a href="#Activity?view=history">View history</a>}
      </div>
      <section className="scan-freshness" aria-label="Scan coverage">
        <div className="section-heading compact-heading"><div><h2>Scan coverage</h2><p>{catalogStatus ? `${catalogStatus.hashedArtifacts.toLocaleString()} of ${catalogStatus.presentArtifacts.toLocaleString()} present files have a cryptographic identity.` : "Checking cryptographic identity coverage…"} Use an integrity scan to establish hashes before relying on exact duplicates or manifests.</p></div></div>
        <div className="simple-list">
          {libraries.map((library) => {
            const health = libraryHealth.find((item) => item.libraryId === library.id);
            const last = health?.lastIncrementalScan ?? health?.lastFullScan ?? null;
            const stale = !last || Date.now() - new Date(last).getTime() > staleAfter;
            return <article key={library.id}><span><b>{library.name}</b><small>{library.hasEntries === false ? "Empty source — scans are paused" : health?.lastFullScan ? `Full scan ${new Date(health.lastFullScan).toLocaleDateString()}` : "No full scan recorded"} · {last ? `last update ${new Date(last).toLocaleDateString()}` : "never scanned"}</small></span><span className={`status-pill ${library.hasEntries === false ? "quiet" : stale ? "warn" : "good"}`}>{library.hasEntries === false ? "Waiting for content" : stale ? "Refresh due" : "Current"}</span></article>;
          })}
        </div>
      </section>
      {!scans.length ? (
        <Empty
          title="No scan history"
          text="A quick scan is the best way to build or refresh the catalog."
          visual="activity"
        />
      ) : (
        <div className="scan-cards">
          {scans.slice(0, 8).map((s) => (
            <article key={s.id}>
              <header>
                <b>{s.mode === "Deep" ? "Full" : s.mode} scan</b>
                <span
                  className={`status-pill ${s.state === "Completed" ? "good" : s.state === "Failed" ? "danger" : "info"}`}
                >
                  {s.state}
                </span>
              </header>
              <p>
                {libraries.find((l) => l.id === s.libraryId)?.name || "Library"}{" "}
                · {s.itemsCompleted.toLocaleString()} files
              </p>
              <div className="progress">
                <i
                  style={{
                    width:
                      s.state === "Completed"
                        ? "100%"
                        : s.itemsTotal
                          ? `${Math.min(100, (s.itemsCompleted / s.itemsTotal) * 100)}%`
                          : "8%",
                  }}
                />
              </div>
              <small>{bytes(s.bytesCompleted)} checked</small>
              <div className="scan-delta" aria-label="Scan changes">
                <span>{s.newItems.toLocaleString()} new</span>
                <span>{s.changedItems.toLocaleString()} changed</span>
                <span>{s.movedItems.toLocaleString()} moved</span>
                <span>{s.deletedItems.toLocaleString()} deleted</span>
                {s.startedAt && s.finishedAt && <span>{formatDuration(new Date(s.finishedAt).getTime() - new Date(s.startedAt).getTime())}</span>}
              </div>
              <details>
                <summary>Technical progress</summary>
                <p>
                  {s.stage}
                  {s.error ? ` · ${s.error}` : ""}
                </p>
              </details>
              <div className="inline-actions">
                {["Discovering", "Processing"].includes(s.state) && (
                  <>
                    <button disabled={activeAction !== null} onClick={() => void action(s.id, "pause")}>{activeAction === `scan-${s.id}-pause` ? "Pausing…" : "Pause"}</button>
                    <button disabled={activeAction !== null} onClick={() => void action(s.id, "cancel")}>
                      {activeAction === `scan-${s.id}-cancel` ? "Cancelling…" : "Cancel"}
                    </button>
                  </>
                )}
                {s.state === "Paused" && (
                  <button disabled={activeAction !== null} onClick={() => void action(s.id, "resume")}>{activeAction === `scan-${s.id}-resume` ? "Resuming…" : "Resume"}</button>
                )}
              </div>
            </article>
          ))}
        </div>
      )}
    </>
  );
}

function formatDuration(milliseconds: number) {
  const seconds = Math.max(0, Math.round(milliseconds / 1000));
  if (seconds < 60) return `${seconds}s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${seconds % 60}s`;
}
function History() {
  const [scans, setScans] = useState<Scan[] | null>(null);
  const [libraries, setLibraries] = useState<Library[]>([]);
  const [showHistoricalFailures, setShowHistoricalFailures] = useState(false);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    setLoadError("");
    Promise.all([api<Scan[]>("/scans", { signal: controller.signal }), api<Library[]>("/libraries", { signal: controller.signal })]).then(
      ([history, roots]) => {
        setScans(history);
        setLibraries(roots);
      },
    ).catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Scan history could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  if (loadError && !scans) return <LoadFailure title="Scan history couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!scans) return <Loading />;
  const finished = scans.filter((scan) =>
    ["Completed", "Failed", "Cancelled"].includes(scan.state),
  );
  const historicalFailures = finished.filter((scan) => scan.state === "Failed" && scan.createdAt && Date.now() - new Date(scan.createdAt).getTime() > 14 * 24 * 60 * 60 * 1000);
  const visibleFinished = showHistoricalFailures ? finished : finished.filter((scan) => !historicalFailures.some((legacy) => legacy.id === scan.id));
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Scan history</h2>
          <p>Recent completed and interrupted runs, with their source and outcome.</p>
        </div>
        {historicalFailures.length > 0 && <button className="secondary compact" onClick={() => setShowHistoricalFailures((value) => !value)}>{showHistoricalFailures ? "Hide historical failures" : `Show ${historicalFailures.length} historical failures`}</button>}
      </div>
      {!visibleFinished.length ? (
        <Empty title="No finished scans" text="Finished, failed and cancelled scans will appear here." />
      ) : <div className="timeline">
      {visibleFinished
        .map((s) => (
          <article key={s.id}>
            <i />
            <span>
              <b>
                {libraries.find((library) => library.id === s.libraryId)?.name ?? "Removed library"} · {s.mode === "Deep" ? "Full" : s.mode} scan
              </b>
              <small>
                {s.state} · {s.itemsCompleted.toLocaleString()} files · {bytes(s.bytesCompleted)}
                {s.startedAt && s.finishedAt
                  ? ` · ${formatDuration(new Date(s.finishedAt).getTime() - new Date(s.startedAt).getTime())}`
                  : ""}
              </small>
              <small>{s.finishedAt ? new Date(s.finishedAt).toLocaleString() : "No finish time recorded"}</small>
              {s.error && <small className="error">{s.error}</small>}
            </span>
          </article>
        ))}
      </div>}
    </>
  );
}
function Snapshots() {
  const [items, setItems] = useState<Snapshot[] | null>(null);
  const [catalogStatus, setCatalogStatus] = useState<Status | null>(null);
  const [name, setName] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [creating, setCreating] = useState(false);
  const load = async (signal?: AbortSignal) => {
    try {
      const [nextItems, nextStatus] = await Promise.all([
        api<Snapshot[]>("/snapshots", { signal }),
        api<Status>("/system/status", { signal }),
      ]);
      if (!signal?.aborted) {
        setItems(nextItems);
        setCatalogStatus(nextStatus);
        setLoadError("");
      }
    } catch (error) {
      if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Snapshots could not be loaded.");
    }
  };
  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [reloadVersion]);
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Integrity snapshots</h2>
          <p>
            Keep immutable SHA-256 reference points and compare archive changes later.
          </p>
        </div>
        <form
          className="inline-form"
          onSubmit={async (e) => {
            e.preventDefault();
            if (creating) return;
            setCreating(true); setLoadError("");
            try {
              await api("/snapshots", { method: "POST", body: JSON.stringify({ name }) });
              setName("");
              await load();
            } catch (error) { setLoadError(error instanceof Error ? error.message : "The snapshot could not be created."); }
            finally { setCreating(false); }
          }}
        >
          <input
            aria-label="Snapshot name"
            required
            value={name}
            onChange={(e) => setName(e.target.value)}
            placeholder="Snapshot name"
          />
          <button
            className="primary"
            disabled={creating || catalogStatus?.hashedArtifacts === 0}
            title={catalogStatus?.hashedArtifacts === 0 ? "Run a full or integrity scan before creating a snapshot." : undefined}
          >
            {creating ? "Creating…" : "Create snapshot"}
          </button>
        </form>
      </div>
      {catalogStatus?.hashedArtifacts === 0 && (
        <div className="operation-load-warning" role="status">
          <span><strong>No hashed files yet.</strong> Run a full or integrity scan before creating a trustworthy snapshot.</span>
          <a className="button secondary compact" href="#Activity?view=scans">Open scans</a>
        </div>
      )}
      {loadError && !items ? (
        <LoadFailure title="Snapshots couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : loadError ? (
        <div className="operation-load-warning" role="alert"><span><strong>Snapshot action failed.</strong> {loadError}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Try again</button></div>
      ) : !items ? (
        <Loading />
      ) : !items.length ? (
        <Empty
          title="No snapshots yet"
          text="Create one after a full or integrity scan."
        />
      ) : (
        <div className="simple-list">
          {items.map((s) => (
            <article key={s.id}>
              <span>
                <b>{s.name}</b>
                <small>
                  {new Date(s.createdAt).toLocaleString()} ·{" "}
                  {s.items.length.toLocaleString()} hashed files{s.items.length === 0 ? " · legacy empty snapshot (not usable as a baseline)" : ""}
                </small>
              </span>
            </article>
          ))}
        </div>
      )}
    </>
  );
}
function Exports() {
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  async function createExport(format: string, label: string) {
    setBusy(format);
    setMessage("");
    setError("");
    try {
      const result = await api<{ fileName: string; format: string; count: number; createdAt: string }>("/exports", {
        method: "POST",
        body: JSON.stringify({ format }),
      });
      setMessage(`Created ${label}: ${result.fileName} · ${result.count.toLocaleString()} records`);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : `${label} could not be created.`);
    } finally {
      setBusy(null);
    }
  }
  async function createCatalogExport(format: string, label: string) {
    setBusy(`catalog-${format}`);
    setMessage("");
    setError("");
    try {
      const result = await api<{ fileName: string; format: string; count: number; createdAt: string }>("/game-catalog/exports", { method: "POST", body: JSON.stringify({ format }) });
      await apiDownload(`/game-catalog/exports/${encodeURIComponent(result.fileName)}`, result.fileName);
      setMessage(`Created and downloaded ${label}: ${result.count.toLocaleString()} games`);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : `${label} could not be created.`);
    } finally { setBusy(null); }
  }
  return (
    <section className="export-options">
      <h2>Export your inventory</h2>
      <p>Create portable records without changing any source file.</p>
      {[
        ["json", "Inventory JSON"],
        ["csv", "Inventory CSV"],
        ["sha256", "Integrity manifest"],
      ].map(([format, label]) => (
        <button
          key={format}
          disabled={busy !== null}
          onClick={() => void createExport(format, label)}
        >
          <span>
            <b>{label}</b>
            <small>Generated locally on this server</small>
          </span>
          <strong>{busy === format ? "Creating…" : "Create"}</strong>
        </button>
      ))}
      <h3>Portable game catalog</h3>
      <p>Exports include cached metadata and personal library context. EmulationStation and Pegasus paths use non-executable <code>ludarium://</code> identifiers because source files remain read-only and are never silently matched by title.</p>
      {[
        ["json", "Complete Ludarium catalog"],
        ["emulationstation", "EmulationStation metadata"],
        ["pegasus", "Pegasus metadata"],
      ].map(([format, label]) => (
        <button key={`catalog-${format}`} disabled={busy !== null} onClick={() => void createCatalogExport(format, label)}>
          <span><b>{label}</b><small>Created locally, then downloaded</small></span>
          <strong>{busy === `catalog-${format}` ? "Creating…" : "Create & download"}</strong>
        </button>
      ))}
      {message && (
        <p className="notice" role="status">
          {message}
        </p>
      )}
      {error && <p className="error" role="alert">{error}</p>}
    </section>
  );
}
