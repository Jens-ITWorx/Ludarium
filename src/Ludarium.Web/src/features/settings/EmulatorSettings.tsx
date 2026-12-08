import { useEffect, useState } from "react";
import { api, platformName } from "../../api/client";
import type { EmulatorOption, EmulatorPlatformSettings, EmulatorSettingsOverview, EmulatorUpdate, EmulatorUpdateOverview, EmulatorValues, InstalledEmulator } from "../../api/types";
import { LoadFailure, Loading } from "../../components/Overlay";

/** One select per setting. An empty value means this scope leaves the setting to the next level. */
export function EmulatorOptionFields({ options, values, inherited, unsetLabel, idPrefix, onChange }: {
  options: EmulatorOption[];
  values: EmulatorValues;
  inherited?: EmulatorValues;
  unsetLabel: string;
  idPrefix: string;
  onChange: (values: EmulatorValues) => void;
}) {
  return <div className="emulator-options">
    {options.map((option) => {
      const inheritedValue = option.values.find((item) => item.value === inherited?.[option.key])?.label;
      return <label className="field" key={option.key} htmlFor={`${idPrefix}-${option.key}`}>
        <span>{option.label}</span>
        <select id={`${idPrefix}-${option.key}`} value={values[option.key] ?? ""} onChange={(event) => {
          const next = { ...values };
          if (event.target.value) next[option.key] = event.target.value; else delete next[option.key];
          onChange(next);
        }}>
          <option value="">{inheritedValue ?? unsetLabel}</option>
          {option.values.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
        </select>
        <small>{option.help}</small>
      </label>;
    })}
  </div>;
}

function PlatformCard({ item, options, onSaved }: {
  item: EmulatorPlatformSettings;
  options: EmulatorOption[];
  onSaved: (item: EmulatorPlatformSettings) => void;
}) {
  const [values, setValues] = useState<EmulatorValues>(item.values);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState("");
  const changed = JSON.stringify(values) !== JSON.stringify(item.values);
  async function save(event: React.FormEvent) {
    event.preventDefault();
    setSaving(true);
    setMessage("");
    try {
      const saved = await api<EmulatorPlatformSettings>(`/emulator-settings/platforms/${item.platform}`, {
        method: "PUT", body: JSON.stringify({ values, expectedVersion: item.version }),
      });
      onSaved(saved);
      setMessage("Saved. It applies the next time a game starts.");
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "The settings could not be saved.");
    } finally {
      setSaving(false);
    }
  }
  const customised = Object.keys(item.values).length;
  // Eleven platforms with seven settings each: only the one being changed is open.
  return <details className="emulator-platform-card">
    <summary>
      <b>{platformName(item.platform)}</b>
      <small>{customised === 0 ? "Emulator defaults" : customised === 1 ? "1 setting changed" : `${customised} settings changed`}</small>
    </summary>
    <form onSubmit={(event) => void save(event)} aria-label={platformName(item.platform)}>
    <EmulatorOptionFields options={options} values={values} unsetLabel="Emulator default" idPrefix={`emulator-${item.platform}`} onChange={setValues} />
    <div className="dialog-actions">
      <button className="primary" disabled={!changed || saving}>{saving ? "Saving…" : "Save"}</button>
    </div>
    {message && <p className="inline-status" role="status">{message}</p>}
    </form>
  </details>;
}

/** A commit or image digest is only useful for comparing, so it is shown short with the rest on hover. */
function shortVersion(version: string) {
  return version.length > 16 ? version.replace(/^sha256:/, "").slice(0, 10) : version;
}

const checkedDate = (value: string | null) => {
  const date = value ? new Date(value) : null;
  return date && !Number.isNaN(date.getTime()) ? date.toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" }) : null;
};

/** What the updater found for one emulator and, when the owner asked, what became of the pull request (ADR 0098). */
function UpdateState({ item, update, pullRequests, onRequest, busy }: {
  item: InstalledEmulator; update: EmulatorUpdate | undefined; pullRequests: boolean; onRequest: () => void; busy: boolean;
}) {
  if (!update) return null;
  const request = update.request;
  if (request?.state === "opened" && request.pullRequest)
    return <a className="emulator-update" href={request.pullRequest} target="_blank" rel="noreferrer">Pull request opened</a>;
  if (request && (request.state === "requested" || request.state === "working"))
    return <small className="emulator-update" role="status">Preparing the pull request…</small>;
  if (!update.updateAvailable)
    return <small className="emulator-update">{update.error ? "Couldn’t check" : "Up to date"}</small>;
  return <span className="emulator-update">
    <small>{update.latest ? `${shortVersion(update.latest)} available` : "Newer version available"}</small>
    {request?.state === "failed" && <small className="emulator-update-failed">{request.message ?? "The pull request couldn’t be prepared."}</small>}
    {pullRequests && <button type="button" className="secondary compact" disabled={busy} onClick={onRequest}
      aria-label={`Prepare update for ${item.name}`}>{busy ? "Asking…" : "Prepare update"}</button>}
  </span>;
}

function InstalledEmulators() {
  const [items, setItems] = useState<InstalledEmulator[] | null>(null);
  const [updates, setUpdates] = useState<EmulatorUpdateOverview | null>(null);
  const [busy, setBusy] = useState("");
  const [requestError, setRequestError] = useState("");
  const loadUpdates = async (signal?: AbortSignal) => {
    try {
      const next = await api<EmulatorUpdateOverview>("/system/emulator-updates", { signal });
      // Only a complete answer counts; anything else reads as "not checked".
      if (!signal?.aborted && next && typeof next.components === "object" && next.components) setUpdates(next);
    } catch {
      // The update overview is optional; the installed list stands on its own.
    }
  };
  useEffect(() => {
    const controller = new AbortController();
    const load = async () => {
      try {
        const next = await api<InstalledEmulator[]>("/system/emulators", { signal: controller.signal });
        if (!controller.signal.aborted) setItems(next);
      } catch {
        if (!controller.signal.aborted) setItems([]);
      }
    };
    void load();
    void loadUpdates(controller.signal);
    return () => controller.abort();
  }, []);
  // While a pull request is being prepared, look again now and then.
  const preparing = Object.values(updates?.components ?? {}).some((entry) => entry.request && ["requested", "working"].includes(entry.request.state));
  useEffect(() => {
    if (!preparing) return;
    const timer = window.setInterval(() => void loadUpdates(), 10_000);
    return () => window.clearInterval(timer);
  }, [preparing]);
  const request = async (key: string) => {
    setBusy(key);
    setRequestError("");
    try {
      await api(`/system/emulators/${encodeURIComponent(key)}/update-request`, { method: "POST" });
      await loadUpdates();
    } catch (error) {
      setRequestError(error instanceof Error ? error.message : "The update couldn’t be requested.");
    } finally {
      setBusy("");
    }
  };
  if (!items?.length) return null;
  const checked = updates?.checked ? checkedDate(updates.checkedAt) : null;
  return <section className="emulator-versions" aria-labelledby="emulator-versions-title">
    <h3 id="emulator-versions-title">Installed versions</h3>
    <p>These come with this Ludarium release and never change by themselves. A newer version arrives as a tested release{updates?.configured ? ": the updater beside Ludarium prepares it as a pull request, and it goes live once the gate has passed and you merge it" : ""}.</p>
    {updates?.configured && <p className="capability-note">{checked ? `Checked ${checked}.` : "Not checked yet."}{updates.checked && !updates.pullRequests ? " The updater shows new versions; to prepare pull requests it needs its Gitea token." : ""}</p>}
    {requestError && <p className="inline-status" role="alert">{requestError}</p>}
    <div className="emulator-version-list">
      {items.map((item) => <div className="detail-row" key={item.key}>
        <span>
          <b>{item.name}</b>
          <small>{item.platforms.map(platformName).join(", ")}</small>
        </span>
        <span className="emulator-version">
          <a href={item.source} target="_blank" rel="noreferrer" title={item.version}><code>{shortVersion(item.version)}</code></a>
          {item.sidecar && <small>{item.available ? "Separate container" : "Separate container, not deployed"}</small>}
          {updates?.checked && <UpdateState item={item} update={updates.components[item.key]} pullRequests={updates.pullRequests}
            busy={busy === item.key} onRequest={() => void request(item.key)} />}
        </span>
      </div>)}
    </div>
  </section>;
}

export function EmulatorSettings() {
  const [overview, setOverview] = useState<EmulatorSettingsOverview | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const load = async (signal?: AbortSignal) => {
    try {
      const next = await api<EmulatorSettingsOverview>("/emulator-settings", { signal });
      if (!signal?.aborted) { setOverview(next); setLoadError(""); }
    } catch (error) {
      if (!signal?.aborted) setLoadError(error instanceof Error ? error.message : "Emulator settings could not be loaded.");
    }
  };
  useEffect(() => { const controller = new AbortController(); void load(controller.signal); return () => controller.abort(); }, [reloadVersion]);
  const configurable = overview?.platforms.filter((item) => item.configurable) ?? [];
  const fixed = overview?.platforms.filter((item) => !item.configurable) ?? [];
  return <>
    <div className="section-heading"><div><h2>Emulators</h2><p>Defaults per platform. A game can override them on its Data tab. What you set here wins each time a game starts; a setting left on the emulator default stays under the player’s own menu.</p></div></div>
    <InstalledEmulators />
    {loadError && !overview ? <LoadFailure title="Emulator settings couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />
      : !overview ? <Loading />
        : <>
          <div className="emulator-platforms">
            {configurable.map((item) => <PlatformCard key={item.platform} item={item} options={overview.options} onSaved={(saved) =>
              setOverview((current) => current && { ...current, platforms: current.platforms.map((entry) => entry.platform === saved.platform ? saved : entry) })} />)}
          </div>
          {fixed.length > 0 && <p className="capability-note">{fixed.map((item) => platformName(item.platform)).join(", ")} use a dedicated player without these settings.</p>}
        </>}
  </>;
}
