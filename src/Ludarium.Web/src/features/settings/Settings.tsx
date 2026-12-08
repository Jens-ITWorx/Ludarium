import { useEffect, useRef, useState } from "react";
import { countOf, formatDate, formatDateTime, formatNumber } from "../../i18n/format";
import { api, apiUpload, bytes, platformName } from "../../api/client";
import type {
  Capabilities,
  ArtworkReviewItem,
  BackupInventory,
  CatalogHealth,
  DiskSpaceStatus,
  HealthData,
  HashBacklogStatus,
  CatalogSource,
  Library,
  LibraryHealth,
  OperationalSettings,
  OperationalMetrics,
  PlatformDefinition,
  ProviderDescriptor,
  ProviderSnapshot,
  Scan,
  FirmwareStatus,
  RemotePlayers,
  RemotePlayerStatus,
} from "../../api/types";
import { ArtworkPreview } from "../../components/ArtworkPreview";
import { Empty, LiveRegion, LoadFailure, Loading, Overlay } from "../../components/Overlay";
import { RouteErrorBoundary } from "../../components/RouteErrorBoundary";
import { EmulatorSettings } from "./EmulatorSettings";
import { LibraryRepair } from "./LibraryRepair";
import { DuplicateGames } from "./DuplicateGames";
import { LibraryOrganisation } from "./LibraryOrganisation";
import { SignInSettings } from "./SignInSettings";
import { gamepadNavigationEnabled, gamepadPreferenceEvent, gamepadPreferenceKey } from "../../components/GamepadNavigation";
const sections = [
  ["libraries", "Libraries"],
  ["scanning", "Scanning"],
  ["backups", "Backups"],
  ["repair", "Playability & naming"],
  ["duplicates", "Duplicate games"],
  ["organisation", "Library organisation"],
  ["catalogs", "Catalogs"],
  ["platforms", "Platforms"],
  ["emulators", "Emulators"],
  ["firmware", "Firmware & keys"],
  ["artwork", "Cover quality"],
  ["appearance", "Appearance"],
  ["signin", "Sign-in"],
  ["system", "System & diagnostics"],
  ["advanced", "Advanced"],
];
export function Settings({ section }: { section: string }) {
  const view = sections.some((s) => s[0] === section) ? section : "libraries";
  return (
    <>
      <header className="page-heading">
        <div>
          <h1>Settings</h1>
          <p>
            Manage archive sources and Ludarium behavior without exposing
            advanced controls by default.
          </p>
        </div>
      </header>
      <div className="settings-layout">
        <label className="settings-section-select field">
          <span>Settings section</span>
          <select aria-label="Settings section" value={view} onChange={(event) => { location.hash = `Settings?view=${event.target.value}`; }}>
            {sections.map(([id, label]) => <option value={id} key={id}>{label}</option>)}
          </select>
        </label>
        <nav aria-label="Settings sections">
          {sections.map(([id, label]) => (
            <a
              className={view === id ? "active" : ""}
              aria-current={view === id ? "page" : undefined}
              href={`#Settings?view=${id}`}
              key={id}
            >
              {label}
            </a>
          ))}
        </nav>
        <section>
          {/* One malformed response used to take the whole Settings route down with it. A section
              now fails on its own, and the navigation beside it keeps working. */}
          <RouteErrorBoundary key={view} area={sections.find(([id]) => id === view)?.[1] ?? "This section"}>
          {view === "libraries" ? (
            <Libraries />
          ) : view === "scanning" ? (
            <Scanning />
          ) : view === "backups" ? (
            <Backups />
          ) : view === "repair" ? (
            <LibraryRepair />
          ) : view === "duplicates" ? (
            <DuplicateGames />
          ) : view === "organisation" ? (
            <LibraryOrganisation />
          ) : view === "catalogs" ? (
            <Catalogs />
          ) : view === "platforms" ? (
            <PlatformDefinitions />
          ) : view === "emulators" ? (
            <EmulatorSettings />
          ) : view === "firmware" ? (
            <FirmwareSettings />
          ) : view === "artwork" ? (
            <ArtworkQuality />
          ) : view === "appearance" ? (
            <Appearance />
          ) : view === "signin" ? (
            <SignInSettings />
          ) : view === "system" ? (
            <System />
          ) : (
            <Advanced />
          )}
          </RouteErrorBoundary>
        </section>
      </div>
    </>
  );
}
function Libraries() {
  const [items, setItems] = useState<Library[] | null>(null);
  const [scans, setScans] = useState<Scan[]>([]);
  const [health, setHealth] = useState<LibraryHealth[]>([]);
  const [adding, setAdding] = useState(false);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [busyLibrary, setBusyLibrary] = useState<string | null>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const load = async (signal?: AbortSignal) => {
    try {
      const [libraries, history, summaries] = await Promise.all([api<Library[]>("/libraries", { signal }), api<Scan[]>("/scans", { signal }), api<LibraryHealth[]>("/libraries/health", { signal })]);
      if (!signal?.aborted) { setItems(libraries); setScans(history); setHealth(summaries); setLoadError(""); }
    } catch (error) { if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Libraries could not be loaded."); }
  };
  useEffect(() => {
    const controller = new AbortController(); void load(controller.signal); return () => controller.abort();
  }, [reloadVersion]);
  async function verify(id: string) {
    if (busyLibrary) return;
    setBusyLibrary(id);
    setLoadError("");
    try {
      await api(`/libraries/${id}/verify`, { method: "POST" });
      await load();
    } catch (error) {
      setLoadError(error instanceof Error ? error.message : "Library safety could not be verified.");
    } finally {
      setBusyLibrary(null);
    }
  }
  async function setEnabled(library: Library, enabled: boolean) {
    if (busyLibrary) return;
    setBusyLibrary(library.id);
    setLoadError("");
    try {
      await api(`/libraries/${library.id}`, {
        method: "PATCH",
        body: JSON.stringify({
          name: library.name,
          enabled,
          hashPolicy: library.hashPolicy,
          inspectArchives: library.inspectArchives,
          maxConcurrency: library.maxConcurrency,
          expectedVersion: library.version,
        }),
      });
      await load();
    } catch (error) {
      setLoadError(error instanceof Error ? error.message : "Library status could not be changed.");
    } finally {
      setBusyLibrary(null);
    }
  }
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Game libraries</h2>
          <p>Every source is expected to remain online and read-only.</p>
        </div>
        <button
          ref={trigger}
          className="primary"
          onClick={() => setAdding(true)}
        >
          Add library
        </button>
      </div>
      {loadError && !items ? (
        <LoadFailure title="Libraries couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : loadError ? (
        <div className="operation-load-warning" role="alert"><span><strong>Library action failed.</strong> {loadError}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Try again</button></div>
      ) : !items ? (
        <Loading />
      ) : !items.length ? (
        <Empty
          title="No libraries configured"
          text="Point Ludarium at a folder of games. It is mounted read-only and inventoried in place; nothing inside it is renamed, moved or changed."
          action={<button className="primary" onClick={() => setAdding(true)}>Add your first library</button>}
        />
      ) : (
        <div className="library-settings">
          {items.map((l) => (
            <article key={l.id}>
              <span
                className={`library-state ${!l.enabled || (l.isAvailable && l.isReadOnly) ? "good" : "warn"}`}
              />
              <div>
                <h3 data-l10n="off">{l.name}</h3>
                <p data-l10n="off">{l.path}</p>
                <div className="status-line">
                  <span>{l.enabled ? "Active" : "Dormant"}</span>
                  <span>{libraryKindLabels[l.kind] ?? l.kind}</span>
                  <span>{l.isAvailable ? "Online" : "Offline"}</span>
                  {l.hasEntries === false && <span>Current source is empty</span>}
                  <span>
                    {l.isReadOnly
                      ? "Read-only protected"
                      : "Safety not confirmed"}
                  </span>
                  <span>{(() => { const scan = scans.find((item) => item.libraryId === l.id); return scan ? `${scan.mode === "Deep" ? "Full" : scan.mode} scan ${scan.state.toLowerCase()} · ${countOf(scan.itemsCompleted, "file", "files")}` : "No scan history"; })()}</span>
                  <span>
                    {l.lastVerifiedAt
                      ? `Checked ${formatDate(l.lastVerifiedAt)}`
                      : "Not checked yet"}
                  </span>
                </div>
                {(() => {
                  const summary = health.find((item) => item.libraryId === l.id);
                  return summary ? (
                    <div className="library-health-facts">
                      <span>{countOf(summary.games, "game", "games")}</span>
                      <span>{countOf(summary.artifacts, "file", "files")}</span>
                      <span>{countOf(summary.detectedPlatforms.length, "platform", "platforms")}</span>
                      <span><b>{summary.lastFullScan ? formatDate(summary.lastFullScan) : "—"}</b> last full scan</span>
                      <span><b>{summary.lastIncrementalScan ? formatDate(summary.lastIncrementalScan) : "—"}</b> last quick scan</span>
                      {l.hasEntries === false && summary.artifacts > 0 && <span><b>Retained</b> catalog protected until this source returns</span>}
                    </div>
                  ) : null;
                })()}
                <details>
                  <summary>Advanced scan settings</summary>
                  <dl className="library-scan-settings">
                    <div><dt>Hash policy</dt><dd>{hashPolicyLabels[l.hashPolicy] ?? l.hashPolicy}</dd></div>
                    <div><dt>Archive inspection</dt><dd>{l.inspectArchives ? "On" : "Off"}</dd></div>
                    <div><dt>Concurrency</dt><dd>{formatNumber(l.maxConcurrency)}</dd></div>
                    <div><dt>Subfolders</dt><dd>{l.recursive ? "Included" : "Not included"}</dd></div>
                  </dl>
                  {l.hashPolicy === "OnDemand" && <p className="capability-note">Integrity scans hash every file on demand; quick scans remain metadata-only.</p>}
                </details>
              </div>
              <div className="row-actions">
                <button disabled={busyLibrary !== null} onClick={() => void setEnabled(l, !l.enabled)}>{busyLibrary === l.id ? "Working…" : l.enabled ? "Make dormant" : "Enable library"}</button>
                <button disabled={busyLibrary !== null} onClick={() => void verify(l.id)}>{busyLibrary === l.id ? "Working…" : l.hasEntries === false ? "Verify source" : "Verify safety"}</button>
                {!l.enabled ? (
                  <button disabled title="Enable this library before scanning.">Scan</button>
                ) : l.hasEntries === false ? (
                  <button disabled title="Add content to the source and verify it before scanning.">Scan</button>
                ) : (
                  <a className="button" href={`#Activity?view=scans`}>Scan</a>
                )}
              </div>
            </article>
          ))}
        </div>
      )}
      {adding && (
        <AddLibrary
          onClose={() => setAdding(false)}
          onAdded={async () => {
            setAdding(false);
            await load();
          }}
          returnFocus={trigger.current}
        />
      )}
    </>
  );
}
const libraryKindLabels: Record<string, string> = { Mixed: "Mixed", ROMs: "ROMs", Windows: "Windows", "Disc images": "Disc images" };
const hashPolicyLabels: Record<string, string> = { Sha256: "SHA-256 for every file", CatalogCompatible: "Catalog-compatible hashes", OnDemand: "On demand" };
function AddLibrary({
  onClose,
  onAdded,
  returnFocus,
}: {
  onClose: () => void;
  onAdded: () => Promise<void>;
  returnFocus: HTMLElement | null;
}) {
  const [step, setStep] = useState(1);
  const [form, setForm] = useState({ name: "", path: "", kind: "Mixed" });
  const [busy, setBusy] = useState(false);
  return (
    <Overlay
      kind="dialog"
      title="Add a game library"
      onClose={onClose}
      returnFocus={returnFocus}
    >
      <form
        className="focused-form"
        onSubmit={async (e) => {
          e.preventDefault();
          if (step === 1) {
            setStep(2);
            return;
          }
          setBusy(true);
          await api("/libraries", {
            method: "POST",
            body: JSON.stringify({
              ...form,
              recursive: true,
              hashPolicy: "OnDemand",
              inspectArchives: true,
              maxConcurrency: 1,
            }),
          });
          await onAdded();
        }}
      >
        <div className="steps">
          <i className="active">1</i>
          <span />
          <i className={step === 2 ? "active" : ""}>2</i>
        </div>
        {step === 1 ? (
          <>
            <p>
              Choose a clear name and the path as mounted inside the Ludarium
              container.
            </p>
            <label className="field">
              <span>Name</span>
              <input
                autoFocus
                required
                value={form.name}
                onChange={(e) => setForm({ ...form, name: e.target.value })}
                placeholder="ROM collection"
              />
            </label>
            <label className="field">
              <span>Container path</span>
              <input
                required
                value={form.path}
                onChange={(e) => setForm({ ...form, path: e.target.value })}
                placeholder="/library/games"
              />
            </label>
          </>
        ) : (
          <>
            <p>
              Confirm how this source should be grouped. Ludarium will verify
              availability and read-only safety before scanning.
            </p>
            <label className="field">
              <span>Library type</span>
              <select
                value={form.kind}
                onChange={(e) => setForm({ ...form, kind: e.target.value })}
              >
                <option>Mixed</option>
                <option>ROMs</option>
                <option>Windows</option>
                <option>Disc images</option>
              </select>
            </label>
            <div className="safety-confirm">
              <b>Source protection</b>
              <p>
                Adding this record does not alter Docker mounts. The host path
                must already be mounted read-only.
              </p>
            </div>
          </>
        )}
        <div className="dialog-actions">
          <button
            type="button"
            onClick={step === 2 ? () => setStep(1) : onClose}
          >
            {step === 2 ? "Back" : "Cancel"}
          </button>
          <button className="primary" disabled={busy}>
            {step === 1 ? "Continue" : busy ? "Adding…" : "Add library"}
          </button>
        </div>
      </form>
    </Overlay>
  );
}
function Scanning() {
  const [settings, setSettings] = useState<OperationalSettings | null>(null);
  const [backlog, setBacklog] = useState<HashBacklogStatus | null>(null);
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [saving, setSaving] = useState(false);
  const [startingHash, setStartingHash] = useState(false);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    api<OperationalSettings>("/system/settings", { signal: controller.signal }).then(setSettings).catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Scanning settings could not be loaded."); });
    // The backlog figure is supporting detail; the settings stay usable without it.
    api<HashBacklogStatus>("/system/hash-backlog", { signal: controller.signal }).then(setBacklog).catch(() => undefined);
    return () => controller.abort();
  }, [reloadVersion]);
  async function hashNow() {
    setStartingHash(true);
    setMessage("");
    try {
      await api("/system/hash-backlog", { method: "POST" });
      setMessage("Hashing is queued. It runs between scans and follows the read-rate cap.");
      setReloadVersion((value) => value + 1);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "Hashing could not be started.");
    } finally {
      setStartingHash(false);
    }
  }
  if (loadError && !settings) return <LoadFailure title="Scanning settings couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!settings) return <Loading />;
  async function save(e: React.FormEvent) {
    e.preventDefault();
    if (!settings || saving) return;
    setSaving(true);
    setMessage("");
    try {
      const saved = await api<OperationalSettings>("/system/settings", {
        method: "PUT",
        body: JSON.stringify({ ...settings, expectedVersion: settings.version }),
      });
      setSettings(saved);
      setMessage("Scanning preferences saved.");
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "Scanning preferences could not be saved.");
    } finally {
      setSaving(false);
    }
  }
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Scanning</h2>
          <p>
            Choose the everyday default. Each scan can still use another mode.
          </p>
        </div>
      </div>
      <form className="settings-form" onSubmit={save}>
        <fieldset>
          <legend>Default scan type</legend>
          {[
            [
              "Quick",
              "Quick scan",
              "Fast inventory update for names, paths and types.",
            ],
            ["Deep", "Full scan", "Hashes and deeper safe inspection."],
            [
              "Integrity",
              "Integrity check",
              "Compare content identities for changes.",
            ],
          ].map(([value, title, text]) => (
            <label className="choice" key={value}>
              <input
                type="radio"
                name="scan"
                checked={settings.defaultScanMode === value}
                onChange={() =>
                  setSettings({ ...settings, defaultScanMode: value })
                }
              />
              <span>
                <b>{title}</b>
                <small>{text}</small>
              </span>
            </label>
          ))}
        </fieldset>
        <fieldset>
          <legend>Nightly maintenance</legend>
          <p className="capability-note">
            Quick scans skip hashing. In the maintenance window Ludarium hashes those files at a capped read rate and pauses whenever a scan needs the disks.
          </p>
          <label className="choice">
            <input type="checkbox" checked={settings.nightlyScanEnabled} onChange={(event) => setSettings({ ...settings, nightlyScanEnabled: event.target.checked })} />
            <span><b>Quick-scan every enabled library at night</b><small>Keeps new, moved and removed files current. Files that disappeared are marked Missing, never deleted.</small></span>
          </label>
          <label className="choice">
            <input type="checkbox" checked={settings.hashBacklogEnabled} onChange={(event) => setSettings({ ...settings, hashBacklogEnabled: event.target.checked })} />
            <span><b>Hash unhashed files at night</b><small>Exact duplicates, moves and catalog matches need a hash.</small></span>
          </label>
          <div className="field-row">
            <label className="field">
              <span>Window opens</span>
              <select value={settings.maintenanceWindowStartHour} onChange={(event) => setSettings({ ...settings, maintenanceWindowStartHour: Number(event.target.value) })}>
                {hours.map((hour) => <option value={hour} key={hour}>{hourLabel(hour)}</option>)}
              </select>
            </label>
            <label className="field">
              <span>Window closes</span>
              <select value={settings.maintenanceWindowEndHour} onChange={(event) => setSettings({ ...settings, maintenanceWindowEndHour: Number(event.target.value) })}>
                {hours.map((hour) => <option value={hour} key={hour}>{hourLabel(hour)}</option>)}
              </select>
            </label>
            <label className="field">
              <span>Read rate</span>
              <select value={settings.hashRateMegabytesPerSecond} onChange={(event) => setSettings({ ...settings, hashRateMegabytesPerSecond: Number(event.target.value) })}>
                {hashRates.map(([rate, label]) => <option value={rate} key={rate}>{label}</option>)}
              </select>
            </label>
          </div>
          {backlog && (
            <div className="backlog-status">
              <p>
                {backlog.files === 0
                  ? "Every present file in an enabled library has a hash."
                  : `${countOf(backlog.files, "file", "files")} (${bytes(backlog.bytes)}) still need a hash.`}
                {backlog.job && (backlog.job.state === "Queued" || backlog.job.state === "Leased") ? " Hashing is running." : ""}
              </p>
              {backlog.files > 0 && <button type="button" onClick={hashNow} disabled={startingHash}>{startingHash ? "Queueing…" : "Hash now"}</button>}
            </div>
          )}
        </fieldset>
        <button className="primary" disabled={saving}>{saving ? "Saving…" : "Save scanning settings"}</button>
        <LiveRegion>{message && <p className="notice">{message}</p>}</LiveRegion>
      </form>
    </>
  );
}
const hours = Array.from({ length: 24 }, (_, hour) => hour);
const hourLabel = (hour: number) => `${String(hour).padStart(2, "0")}:00`;
const hashRates: [number, string][] = [[10, "10 MB/s"], [25, "25 MB/s"], [40, "40 MB/s"], [80, "80 MB/s"], [160, "160 MB/s"], [0, "Unlimited"]];
const backupIntervals: [number, string][] = [[0, "Off"], [6, "Every 6 hours"], [12, "Every 12 hours"], [24, "Daily"], [168, "Weekly"]];
function Backups() {
  const [settings, setSettings] = useState<OperationalSettings | null>(null);
  const [inventory, setInventory] = useState<BackupInventory | null>(null);
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [saving, setSaving] = useState(false);
  const [starting, setStarting] = useState(false);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    Promise.all([
      api<OperationalSettings>("/system/settings", { signal: controller.signal }),
      api<BackupInventory>("/system/backups", { signal: controller.signal }),
    ]).then(([loadedSettings, loadedInventory]) => { setSettings(loadedSettings); setInventory(loadedInventory); })
      .catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Backups could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  if (loadError && !settings) return <LoadFailure title="Backups couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!settings || !inventory) return <Loading />;
  async function save(e: React.FormEvent) {
    e.preventDefault();
    if (!settings || saving) return;
    setSaving(true);
    setMessage("");
    try {
      const saved = await api<OperationalSettings>("/system/settings", {
        method: "PUT",
        body: JSON.stringify({ ...settings, expectedVersion: settings.version }),
      });
      setSettings(saved);
      setMessage("Backup schedule saved.");
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The backup schedule could not be saved.");
    } finally {
      setSaving(false);
    }
  }
  async function backUpNow() {
    setStarting(true);
    setMessage("");
    try {
      await api("/system/backups", { method: "POST" });
      setMessage("A backup is queued. It appears here once it is written and verified.");
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The backup could not be started.");
    } finally {
      setStarting(false);
    }
  }
  const latest = inventory.items[0];
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Backups</h2>
          <p>
            Verified copies of the catalog database: games, decisions, overrides and history. Library files are never part of a backup.
          </p>
        </div>
        {inventory.enabled && <button onClick={backUpNow} disabled={starting}>{starting ? "Queueing…" : "Back up now"}</button>}
      </div>
      {!inventory.enabled ? (
        <Empty
          title="No backup location is configured"
          text="Mount a writable directory and set LUDARIUM_BACKUP_PATH to it. Keep a copy off this server as well; a backup on the same disk does not survive that disk."
        />
      ) : (
        <>
          <form className="settings-form" onSubmit={save}>
            <label className="field">
              <span>Schedule</span>
              <select value={settings.backupIntervalHours} onChange={(event) => setSettings({ ...settings, backupIntervalHours: Number(event.target.value) })}>
                {backupIntervals.map(([hours, label]) => <option value={hours} key={hours}>{label}</option>)}
              </select>
            </label>
            <label className="field">
              <span>Backups to keep</span>
              <input type="number" min={1} max={90} value={settings.backupRetentionCount}
                onChange={(event) => setSettings({ ...settings, backupRetentionCount: Number(event.target.value) })} />
            </label>
            <button className="primary" disabled={saving}>{saving ? "Saving…" : "Save backup schedule"}</button>
          </form>
          <LiveRegion>{message && <p className="notice">{message}</p>}</LiveRegion>
          {!inventory.items.length ? (
            <Empty title="No backups yet" text="The first scheduled backup is written within a few minutes, or start one now." />
          ) : (
            <>
              <p className="capability-note">
                Latest backup {formatDateTime(latest.createdAt)} · {countOf(inventory.items.length, "backup", "backups")} kept in {inventory.directory}
              </p>
              <div className="simple-list backup-list">
                {inventory.items.map((item) => (
                  <article key={item.name}>
                    <span>
                      <b>{formatDateTime(item.createdAt)}</b>
                      <small>{item.name} · {bytes(item.size)}{item.sha256 ? ` · SHA-256 ${item.sha256.slice(0, 12)}…` : ""}</small>
                    </span>
                  </article>
                ))}
              </div>
            </>
          )}
        </>
      )}
    </>
  );
}
function Catalogs() {
  const [items, setItems] = useState<CatalogSource[] | null>(null);
  const [providers, setProviders] = useState<ProviderSnapshot[]>([]);
  const [descriptors, setDescriptors] = useState<ProviderDescriptor[]>([]);
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    Promise.all([api<CatalogSource[]>("/catalog-sources", { signal: controller.signal }), api<ProviderSnapshot[]>("/providers", { signal: controller.signal }), api<ProviderDescriptor[]>("/metadata/providers", { signal: controller.signal })]).then(([catalogs, snapshots, nextDescriptors]) => {
      setItems(catalogs); setProviders(snapshots); setDescriptors(nextDescriptors);
    }).catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Catalog settings could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Identification catalogs</h2>
          <p>
            Optional local catalog files can improve identification. Ludarium
            remains fully usable offline.
          </p>
        </div>
      </div>
      <div className="settings-actions">
        <button className="secondary" onClick={async () => {
          await api("/games/metadata/enrich", { method: "POST" });
          setMessage("Metadata refresh queued. Cached information remains available while providers are offline.");
        }}>Refresh game information</button>
        <button className="secondary" onClick={async () => {
          await api("/games/artwork/enrich", { method: "POST" });
          setMessage("Cover quality refresh queued. Existing selected covers remain available while candidates are checked.");
        }}>Refresh cover quality</button>
        {message && <small role="status">{message}</small>}
      </div>
      <div className="provider-grid">
        {descriptors.map((provider) => {
          const snapshot = providers.find((item) => item.provider === provider.name);
          return <article key={provider.id}>
            <header><span><b>{provider.name}</b><small>{provider.capabilities.join(" · ")}</small></span><span className={`status-pill ${provider.configured ? snapshot?.state === "Degraded" ? "warn" : "good" : "quiet"}`}>{provider.configured ? snapshot?.state ?? "Configured" : "Optional"}</span></header>
            <p>{provider.message || (snapshot?.lastSuccessfulSyncAt ? `Last successful sync ${formatDateTime(snapshot.lastSuccessfulSyncAt)}.` : "Ready for the next metadata refresh.")}</p>
            <div className="inline-actions"><a href={provider.attributionUrl} target="_blank" rel="noreferrer">Provider documentation ↗</a><button className="secondary compact" onClick={async () => {
              setMessage(`Validating ${provider.name}…`);
              try {
                const result = await api<import("../../api/types").ProviderValidationResult>(`/metadata/providers/${provider.id}/validate`, { method: "POST" });
                setMessage(`${provider.name}: ${result.message}`);
                setProviders(await api<ProviderSnapshot[]>("/providers"));
              } catch (error) { setMessage(error instanceof Error ? error.message : `${provider.name} validation failed.`); }
            }}>Validate</button></div>
          </article>;
        })}
      </div>
      {providers.length > 0 && <div className="simple-list">
        {providers.map((provider) => { const expired = new Date(provider.expiresAt).getTime() <= Date.now(); return <article key={provider.id}>
          <span><b>{provider.provider}</b><small>Snapshot {provider.version} · cached {formatDate(provider.retrievedAt)} · {provider.lastSuccessfulSyncAt ? `last successful ${formatDate(provider.lastSuccessfulSyncAt)}` : "no successful sync"}</small></span>
          <span className={`status-pill ${provider.state === "Ready" && !expired ? "good" : "warn"}`}>{expired || provider.state === "Expired" ? "Refresh due" : provider.state}</span>
        </article>})}
      </div>}
      {loadError && !items ? (
        <LoadFailure title="Catalog settings couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : !items ? (
        <Loading />
      ) : !items.length ? (
        <Empty
          title="No identification catalogs"
          text="Your scanned inventory and review workflows continue to work without external metadata."
        />
      ) : (
        <div className="simple-list">
          {items.map((c) => (
            <article key={c.id}>
              <span>
                <b>{c.name}</b>
                <small>
                  {c.format} · version {c.version} ·{" "}
                  {formatNumber(c.entryCount)} entries
                </small>
              </span>
              <span className="status-pill good">{c.state}</span>
            </article>
          ))}
        </div>
      )}
    </>
  );
}

/** A hardware-led title for a runtime card, so a player that serves two consoles names both. */
function playerHeading(player: RemotePlayerStatus) {
  return `${player.platforms.map(platformName).join(" & ")} player`;
}

function FirmwareSettings() {
  const [items, setItems] = useState<FirmwareStatus[] | null>(null);
  const [remotePlayers, setRemotePlayers] = useState<RemotePlayers | null>(null);
  const [busy, setBusy] = useState("");
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const load = async (signal?: AbortSignal) => {
    try {
      const [nextItems, nextRemotePlayers] = await Promise.all([api<FirmwareStatus[]>("/firmware", { signal }), api<RemotePlayers>("/system/remote-players", { signal })]);
      if (!signal?.aborted) { setItems(nextItems); setRemotePlayers(nextRemotePlayers); setLoadError(""); }
    } catch (error) { if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Firmware status could not be loaded."); }
  };
  useEffect(() => { const controller = new AbortController(); void load(controller.signal); return () => controller.abort(); }, [reloadVersion]);
  async function upload(item: FirmwareStatus, file: File) {
    const key = `${item.platform}/${item.slot}`;
    setBusy(key); setMessage("");
    try {
      await apiUpload(`/firmware/${item.platform}/${item.slot}`, file, { "X-Ludarium-Filename": file.name });
      setMessage(`${item.label} is now stored in Ludarium's app-owned vault.`);
      await load();
    } catch (error) { setMessage(error instanceof Error ? error.message : "The upload failed."); }
    finally { setBusy(""); }
  }
  return <>
    <div className="section-heading"><div><h2>Firmware & keys</h2><p>Supply only files you own. Ludarium stores them in its private app data and never searches, copies, or modifies your read-only game libraries.</p></div></div>
    <p className="capability-note">A configured file does not imply playable support. Browser delivery is limited to an allowlisted core and a short-lived play capability; key sets are never exposed through a general download endpoint.</p>
    {message && <p className="notice" role="status">{message}</p>}
    {remotePlayers && Object.values(remotePlayers).map((player) => <section
      key={player.key} className="switch-runtime-card" aria-labelledby={`${player.key}-runtime-title`}>
      <div className="switch-runtime-copy">
        <span className="eyebrow">Remote runtime</span>
        <h3 id={`${player.key}-runtime-title`}>{playerHeading(player)}</h3>
        <p>{player.message}</p>
        <a className="button primary" href={`#Library?view=games&platform=${encodeURIComponent(player.platforms[0])}`}>
          Browse {platformName(player.platforms[0])} games
        </a>
      </div>
      <dl className="switch-runtime-checks">
        <div><dt>Embedded in Ludarium</dt><dd className={player.embeddedAvailable ? "ready" : "waiting"}>{player.embeddedAvailable ? "Ready" : "Not configured"}</dd></div>
        {/* Configuration alone no longer counts as connected: the sidecar answers a live probe. */}
        <div><dt>{player.emulator} runtime</dt><dd className={player.reachable ? "ready" : "waiting"}>{player.reachable ? "Connected" : player.configured ? "Not answering" : "Unavailable"}</dd></div>
        {player.prodKeysConfigured !== null && <div><dt>prod.keys</dt><dd className={player.prodKeysConfigured ? "ready" : "waiting"}>{player.prodKeysConfigured ? "Configured" : "Missing"}</dd></div>}
        {player.titleKeysConfigured !== null && <div><dt>title.keys</dt><dd className={player.titleKeysConfigured ? "ready" : "waiting"}>{player.titleKeysConfigured ? "Configured" : "Optional / missing"}</dd></div>}
        <div><dt>Source {player.platforms.length > 1 ? "libraries" : "library"}</dt><dd className={player.sourceLibraryReadOnly ? "ready" : "waiting"}>{player.sourceLibraryReadOnly ? "Read-only" : "Check mounts"}</dd></div>
        <div><dt>Exact-title launch</dt><dd className={player.exactGameLaunch ? "ready" : "waiting"}>{player.exactGameLaunch ? "Supported" : `Choose title in ${player.emulator}`}</dd></div>
        <div><dt>Savestates</dt><dd className={player.supportsSavestates ? "ready" : "quiet"}>{player.supportsSavestates ? "Supported" : "Not exposed by this runtime"}</dd></div>
        <div><dt>Vault save data</dt><dd className={player.automaticRestore ? "ready" : "waiting"}>{player.automaticRestore ? "Capture & restore" : "Unavailable"}</dd></div>
        <div><dt>Running title</dt><dd className={player.running ? "ready" : "quiet"}>{player.running ? "Playing now" : "Idle"}</dd></div>
      </dl>
    </section>)}
    {loadError && !items ? <LoadFailure title="Firmware status couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} /> : !items ? <Loading /> : !items.length && !Object.keys(remotePlayers ?? {}).length ? <Empty title="No firmware or keys are needed yet" text="None of the players on this server asks for firmware or key files. When one does, its slots appear here." /> : <div className="firmware-list">{items.map((item) => {
      const key = `${item.platform}/${item.slot}`;
      return <article key={key}>
        <div><span className={`status-pill ${item.asset ? "good" : "quiet"}`}>{item.asset ? "Configured" : "Missing"}</span><h3>{item.label}</h3><p>{platformName(item.platform)} · {item.runtimeState}</p></div>
        <dl><div><dt>Slot</dt><dd>{item.slot}</dd></div><div><dt>Accepted</dt><dd>{item.extensions.join(", ")} · max {bytes(item.maximumBytes)}</dd></div>{item.asset && <><div><dt>Stored file</dt><dd>{item.asset.fileName} · {bytes(item.asset.length)}</dd></div><div><dt>Evidence</dt><dd>SHA-256 {item.asset.sha256Prefix}…</dd></div></>}</dl>
        <div className="row-actions">
          <label className={`button ${busy === key ? "disabled" : ""}`}>{busy === key ? "Uploading…" : item.asset ? "Replace" : "Upload"}<input type="file" hidden disabled={busy === key} accept={item.extensions.join(",")} onChange={(event) => { const file = event.target.files?.[0]; if (file) void upload(item, file); event.target.value = ""; }} /></label>
          {item.asset && <button disabled={busy === key} onClick={async () => { setBusy(key); try { await api(`/firmware/${item.asset!.id}?expectedVersion=${item.asset!.version}`, { method: "DELETE" }); setMessage(`${item.label} was removed from the app-owned vault.`); await load(); } finally { setBusy(""); } }}>Remove</button>}
        </div>
      </article>;
    })}</div>}
  </>;
}

function PlatformDefinitions() {
  const [items, setItems] = useState<PlatformDefinition[] | null>(null);
  const [form, setForm] = useState({ id: "", name: "", category: "Other", aliases: "", enabled: true });
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [creating, setCreating] = useState(false);
  const load = async (signal?: AbortSignal) => { try { const next = await api<PlatformDefinition[]>("/platform-definitions", { signal }); if (!signal?.aborted) { setItems(next); setLoadError(""); } } catch (error) { if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Platform definitions could not be loaded."); } };
  useEffect(() => { const controller = new AbortController(); void load(controller.signal); return () => controller.abort(); }, [reloadVersion]);
  async function create(event: React.FormEvent) {
    event.preventDefault();
    if (creating) return;
    setCreating(true);
    setMessage("");
    try {
      const created = await api<PlatformDefinition>("/platform-definitions", { method: "POST", body: JSON.stringify({ ...form, aliases: form.aliases.split(",").map((alias) => alias.trim()).filter(Boolean) }) });
      setForm({ id: "", name: "", category: "Other", aliases: "", enabled: true });
      setMessage(`${created.name} added as a metadata-only custom platform.`);
      await load();
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The custom platform could not be added.");
    } finally {
      setCreating(false);
    }
  }
  const groups = (items ?? []).reduce<Record<string, PlatformDefinition[]>>((result, item) => {
    (result[item.category] ??= []).push(item);
    return result;
  }, {});
  return <>
    <div className="section-heading"><div><h2>Platform definitions</h2><p>Built-ins describe recognized systems. Custom definitions improve browsing and provider matching but never imply executable or file-format support.</p></div></div>
    <form className="platform-definition-form" onSubmit={(event) => void create(event)}>
      <label className="field"><span>Stable id</span><input required pattern="[a-z0-9]+(?:-[a-z0-9]+)*" value={form.id} onChange={(event) => setForm({ ...form, id: event.target.value.toLowerCase() })} placeholder="my-console" /></label>
      <label className="field"><span>Name</span><input required value={form.name} onChange={(event) => setForm({ ...form, name: event.target.value })} /></label>
      <label className="field"><span>Category</span><input required value={form.category} onChange={(event) => setForm({ ...form, category: event.target.value })} /></label>
      <label className="field"><span>Aliases</span><input value={form.aliases} onChange={(event) => setForm({ ...form, aliases: event.target.value })} placeholder="alias-one, alias-two" /></label>
      <button className="primary" disabled={creating}>{creating ? "Adding…" : "Add custom platform"}</button>
    </form>
    {message && <p className="notice" role="status">{message}</p>}
    {loadError && !items ? <LoadFailure title="Platform definitions couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} /> : !items ? <Loading /> : <div className="platform-definition-list">{Object.entries(groups).map(([category, definitions]) => <section key={category}><h3>{category}</h3>{definitions.map((item) => <article key={item.id}><span><b>{item.name}</b><small>{item.id}{item.aliases.length ? ` · aliases ${item.aliases.join(", ")}` : ""} · {item.metadataOnly ? "metadata only" : "fixture-verified analyzer"}</small></span><span className={`status-pill ${item.enabled ? "good" : "quiet"}`}>{item.custom ? "Custom" : "Built-in"}</span>{item.custom && <button onClick={async () => { await api(`/platform-definitions/${item.id}`, { method: "PUT", body: JSON.stringify({ platform: { id: item.id, name: item.name, category: item.category, aliases: item.aliases, enabled: !item.enabled }, expectedVersion: item.version }) }); await load(); }}>{item.enabled ? "Disable" : "Enable"}</button>}</article>)}</section>)}</div>}
  </>;
}
function ArtworkQuality() {
  const [items, setItems] = useState<ArtworkReviewItem[] | null>(null);
  const [message, setMessage] = useState("");
  const [filter, setFilter] = useState("all");
  const [refreshing, setRefreshing] = useState(false);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const load = async (signal?: AbortSignal) => { try { const next = await api<ArtworkReviewItem[]>("/artwork/review-items", { signal }); if (!signal?.aborted) { setItems(next); setLoadError(""); } } catch (error) { if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Cover quality could not be loaded."); } };
  useEffect(() => { const controller = new AbortController(); void load(controller.signal); return () => controller.abort(); }, [reloadVersion]);
  const visible = (items ?? []).filter((item) => filter === "all" || (filter === "needs-review" ? item.artwork.verificationStatus === "NeedsReview" : item.artwork.qualityScore < 60)).toSorted((left, right) => left.artwork.qualityScore - right.artwork.qualityScore || left.title.localeCompare(right.title));
  const needsReview = (items ?? []).filter((item) => item.artwork.verificationStatus === "NeedsReview").length;
  return <>
    <div className="section-heading"><div><h2>Cover quality queue</h2><p>Review the lowest-confidence selected covers first. Choosing a candidate or uploading one remains an explicit operator decision.</p></div><button className="secondary" disabled={refreshing} onClick={async () => { setRefreshing(true); try { await api("/games/artwork/enrich", { method: "POST" }); setMessage("Cover-quality refresh queued. Existing covers remain available while candidates are checked."); } catch (error) { setMessage(error instanceof Error ? error.message : "Could not queue a cover-quality refresh."); } finally { setRefreshing(false); } }}>{refreshing ? "Queuing…" : "Refresh candidates"}</button></div>
    {message && <p className="notice" role="status">{message}</p>}
    {loadError && !items ? <LoadFailure title="Cover quality couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} /> : !items ? <Loading /> : !items.length ? <Empty title="Cover quality is clear" text="No selected covers currently need review." /> : <><div className="wishlist-toolbar"><label className="field"><span>Show</span><select value={filter} onChange={(event) => setFilter(event.target.value)}><option value="all">All {items.length} queued covers</option><option value="needs-review">{needsReview} needing review</option><option value="low">Below quality 60</option></select></label><p className="capability-note">Verified platform box fronts are selected automatically. Uncertain images remain here for review.</p></div>{!visible.length ? <Empty title="No covers in this filter" text="Try a broader cover-quality filter." /> : <div className="simple-list artwork-review-list">{visible.map(({ gameId, title, artwork }) => <article key={`${gameId}:${artwork.platform ?? "global"}`}><ArtworkPreview gameId={gameId} title={title} candidateId={artwork.id} platform={artwork.platform} /><span><b>{title}</b><small>{artwork.platform ? `${platformName(artwork.platform)} · ` : ""}{artwork.source} · quality {artwork.qualityScore.toFixed(0)}/100 · {artwork.verificationStatus.replace(/([A-Z])/g, " $1").trim()}</small></span><a className="button" href={`#Library?view=games&id=${gameId}${artwork.platform ? `&platform=${encodeURIComponent(artwork.platform)}` : ""}`}>Review cover</a></article>)}</div>}</>}
  </>;
}
function Appearance() {
  const [current, setCurrent] = useState(
    () => localStorage.getItem("ludarium.theme") || "system",
  );
  const choose = (theme: string) => {
    localStorage.setItem("ludarium.theme", theme);
    setCurrent(theme);
    dispatchEvent(new Event("ludarium:theme"));
  };
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Appearance</h2>
          <p>
            Choose a calm theme for this browser. Reduced-motion preferences are
            always respected.
          </p>
        </div>
      </div>
      <div className="theme-options">
        {[
          ["system", "System"],
          ["dark", "Dark"],
          ["light", "Light"],
        ].map(([id, label]) => (
          <button
            className={current === id ? "selected" : ""}
            onClick={() => choose(id)}
            key={id}
          >
            <i className={id} />
            <b>{label}</b>
            <small>
              {id === "system" ? "Follow this device" : id === "dark" ? "Dark interface" : "Light interface"}
            </small>
          </button>
        ))}
      </div>
      <ControllerNavigation />
    </>
  );
}

/**
 * Controller navigation was invisible until a pad happened to be connected, and could not be turned
 * off — so a controller plugged in for a game still moved the interface's focus.
 */
function ControllerNavigation() {
  const [enabled, setEnabled] = useState(gamepadNavigationEnabled);
  const choose = (value: boolean) => {
    localStorage.setItem(gamepadPreferenceKey, value ? "on" : "off");
    setEnabled(value);
    dispatchEvent(new Event(gamepadPreferenceEvent));
  };
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Controller navigation</h2>
          <p>Move through Ludarium with a connected gamepad, for a couch or cabinet setup.</p>
        </div>
        <button className={enabled ? "secondary" : "primary"} onClick={() => choose(!enabled)}
          aria-pressed={enabled}>
          {enabled ? "Turn off" : "Turn on"}
        </button>
      </div>
      <dl className="controller-legend">
        <div><dt>D-pad or left stick</dt><dd>Move between controls</dd></div>
        <div><dt>A</dt><dd>Activate the focused control</dd></div>
        <div><dt>B</dt><dd>Close a dialog, or return Home</dd></div>
        <div><dt>Menu</dt><dd>Open search</dd></div>
      </dl>
      <p className="capability-note">
        {enabled
          ? "A connected controller can move focus here. Ludarium hands the controller to the game while a player is open."
          : "Ludarium ignores connected controllers. A game still receives its own input while a player is open."}
      </p>
    </>
  );
}
const supportLevelLabels: Record<string, string> = { Verified: "Verified", Static: "Static", Partial: "Partial", Experimental: "Experimental" };
const catalogStateLabel: Record<string, string> = { Healthy: "Healthy", Degraded: "Needs attention", Offline: "Offline", NotConfigured: "Not configured" };
const diskStateLabel: Record<string, string> = { Ok: "Enough space", Low: "Low on space", Critical: "Critically low", Unknown: "Not reported" };
function System() {
  const [metrics, setMetrics] = useState<OperationalMetrics | null>(null);
  const [catalogHealth, setCatalogHealth] = useState<CatalogHealth | null>(null);
  const [disk, setDisk] = useState<DiskSpaceStatus | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    api<OperationalMetrics>("/system/metrics", { signal: controller.signal }).then(setMetrics).catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "System metrics could not be loaded."); });
    Promise.resolve().then(() => api<CatalogHealth>("/system/catalog-health", { signal: controller.signal }))
      .then((health) => { if (!controller.signal.aborted) setCatalogHealth(health); }).catch(() => undefined);
    Promise.resolve().then(() => api<HealthData>("/system/health", { signal: controller.signal }))
      .then((health) => { if (!controller.signal.aborted) setDisk(health?.disk ?? null); }).catch(() => undefined);
    return () => controller.abort();
  }, [reloadVersion]);
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>System & diagnostics</h2>
          <p>
            Local status and privacy guarantees for this self-hosted instance.
          </p>
        </div>
      </div>
      {loadError && <div className="operation-load-warning" role="status"><span><strong>Live metrics unavailable.</strong> {loadError}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Try again</button></div>}
      <div className="system-cards">
        <article>
          <b>Operational pulse</b>
          <p>{metrics?.jobs && metrics.scans ? `${formatNumber(metrics.jobs.active ?? 0)} active jobs · ${formatNumber(metrics.jobs.queued ?? 0)} queued · ${formatNumber(metrics.scans.averageItemsPerSecond ?? 0)} files/s` : metrics || loadError ? "Not reported by this server" : "Loading current activity…"}</p>
        </article>
        <article>
          <b>Review & artwork</b>
          <p>{metrics?.review && metrics.artwork ? `${formatNumber(metrics.review.items ?? 0)} items in ${formatNumber(metrics.review.groups ?? 0)} groups · ${formatNumber(metrics.artwork.needingReview ?? 0)} games have a cover candidate to review` : metrics || loadError ? "Not reported by this server" : "Loading quality metrics…"}</p>
        </article>
        <article className="catalog-health">
          <b>Providers & catalogs</b>
          {catalogHealth ? <>
            <span className={`status-pill ${catalogHealth.state === "Healthy" ? "good" : catalogHealth.state === "NotConfigured" ? "" : "warn"}`}>{catalogStateLabel[catalogHealth.state] ?? catalogHealth.state}</span>
            <p>{`${countOf(catalogHealth.providers.filter((provider) => provider.configured).length, "provider configured", "providers configured")} · ${countOf(catalogHealth.catalogs.length, "identification catalog", "identification catalogs")}`}</p>
            {catalogHealth.issues.length > 0 && <ul>{catalogHealth.issues.slice(0, 4).map((issue) => <li key={issue}>{issue}</li>)}</ul>}
            <a href="#Settings?view=catalogs">Manage providers and catalogs</a>
          </> : <p>{metrics?.providers ? `${formatNumber(metrics.providers.configured ?? 0)} configured · ${formatNumber(metrics.providers.degraded ?? 0)} degraded` : metrics || loadError ? "Not reported by this server" : "Loading provider health…"}</p>}
        </article>
        {disk && disk.volumes.length > 0 && (
          <article className="catalog-health">
            <b>Disk space</b>
            <span className={`status-pill ${disk.state === "Ok" ? "good" : disk.state === "Unknown" ? "" : "warn"}`}>{diskStateLabel[disk.state] ?? disk.state}</span>
            <ul>{disk.volumes.map((volume) => <li key={volume.name}><span>{volume.name}</span>: {volume.freeBytes === null ? <span>not reported</span> : <>{bytes(volume.freeBytes)} <span>free</span></>}</li>)}</ul>
          </article>
        )}
        <article>
          <b>Offline core</b>
          <p>
            Inventory, scanning, attention, integrity and exports do not require
            an external service.
          </p>
        </article>
        <article>
          <b>Private by default</b>
          <p>No telemetry or cloud authentication dependency is enabled.</p>
        </article>
        <article>
          <b>Safe diagnostics</b>
          <p>
            Support bundles redact library paths and never include the
            administrator token.
          </p>
        </article>
      </div>
    </>
  );
}
function Advanced() {
  const [caps, setCaps] = useState<Capabilities | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    api<Capabilities>("/system/capabilities", { signal: controller.signal }).then(setCaps).catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Advanced capabilities could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Advanced capabilities</h2>
          <p>
            Precise analyzer support for troubleshooting and technical planning.
          </p>
        </div>
      </div>
      {loadError && !caps ? (
        <LoadFailure title="Advanced capabilities couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      ) : !caps ? (
        <Loading />
      ) : (
        <>
          <div className="capability-summary">
            <span>
              <span>Source mutation</span>
              <b>{caps.sourceMutation ? "Enabled" : "Disabled"}</b>
            </span>
            <span>
              <span>Executable launch</span>
              <b>{caps.executableLaunch ? "Enabled" : "Disabled"}</b>
            </span>
            <span>
              <span>Telemetry</span>
              <b>{caps.telemetry ? "Enabled" : "Disabled"}</b>
            </span>
          </div>
          <details className="capabilities">
            <summary>Analyzer capability list</summary>
            {!(caps.formats ?? []).length && <p className="capability-note">This server reported no analyzer formats.</p>}
            {(caps.formats ?? []).map((f) => (
              <div key={f.id}>
                <span>
                  <b>{platformName(f.id)}</b>
                  <small>{`${supportLevelLabels[f.level] ?? f.level} · version ${f.version}`}</small>
                </span>
                <span
                  className={`status-pill ${f.supported ? "good" : "quiet"}`}
                >
                  {f.supported ? "Supported" : "Unavailable"}
                </span>
              </div>
            ))}
          </details>
        </>
      )}
    </>
  );
}
