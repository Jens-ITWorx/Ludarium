import { useEffect, useState } from "react";
import { countOf, formatDateTime, formatNumber } from "../../i18n/format";
import { api, platformName } from "../../api/client";
import type { DuplicateGameGroup, GameMergePreview, GameMergeSummary } from "../../api/types";
import { useConfirm } from "../../components/ConfirmDialog";
import { Empty, LiveRegion, LoadFailure, Loading } from "../../components/Overlay";

/**
 * Games whose titles fold to the same key, merged one group at a time after a preview. A merge keeps
 * every operator decision, moves files, releases, claims, covers and save data to the surviving game,
 * and can be undone while nothing has changed since.
 */
export function DuplicateGames() {
  const [groups, setGroups] = useState<DuplicateGameGroup[] | null>(null);
  const [merges, setMerges] = useState<GameMergeSummary[]>([]);
  const [previews, setPreviews] = useState<Record<string, GameMergePreview>>({});
  const [message, setMessage] = useState("");
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [busy, setBusy] = useState("");
  const confirmation = useConfirm();
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    Promise.all([
      api<DuplicateGameGroup[]>("/games/duplicates", { signal: controller.signal }),
      api<GameMergeSummary[]>("/games/merges?limit=20", { signal: controller.signal }),
    ]).then(([loadedGroups, loadedMerges]) => { setGroups(loadedGroups); setMerges(loadedMerges); })
      .catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "Duplicate games could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  if (loadError && !groups) return <LoadFailure title="Duplicate games couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!groups) return <Loading />;

  const others = (group: DuplicateGameGroup) => group.games.filter((game) => game.id !== group.suggestedSurvivorId).map((game) => game.id);
  async function run(key: string, action: () => Promise<void>) {
    setBusy(key);
    setMessage("");
    try { await action(); }
    catch (error) { setMessage(error instanceof Error ? error.message : "The action could not be completed."); }
    finally { setBusy(""); }
  }
  const preview = (group: DuplicateGameGroup) => run(group.titleKey, async () => {
    const result = await api<GameMergePreview>("/games/merge-preview", {
      method: "POST", body: JSON.stringify({ survivorId: group.suggestedSurvivorId, mergedIds: others(group) }),
    });
    setPreviews((current) => ({ ...current, [group.titleKey]: result }));
  });
  const merge = (group: DuplicateGameGroup) => confirmation.confirm({
    title: `Merge ${countOf(group.games.length, "game", "games")} into one?`,
    body: <p>{`Everything attached to the other ${group.games.length === 2 ? "game" : "games"} moves to “${group.title}”. You can undo this from the history below until the game changes again.`}</p>,
    confirmLabel: "Merge games",
    onConfirm: () => run(group.titleKey, async () => {
      const expectedVersions = Object.fromEntries(group.games.map((game) => [game.id, game.version]));
      await api("/games/merge", {
        method: "POST", body: JSON.stringify({ survivorId: group.suggestedSurvivorId, mergedIds: others(group), expectedVersions }),
      });
      setMessage(`“${group.title}” is now one game.`);
      setReloadVersion((value) => value + 1);
    }),
  });
  const undo = (merge: GameMergeSummary) => run(merge.id, async () => {
    await api(`/games/merges/${merge.id}/undo`, { method: "POST" });
    setMessage(`The merge of “${merge.title}” was undone.`);
    setReloadVersion((value) => value + 1);
  });
  const cleanLinks = () => run("links", async () => {
    const result = await api<{ removed: number }>("/games/dangling-links/cleanup", { method: "POST" });
    setMessage(result.removed ? `${countOf(result.removed, "file link", "file links")} to games that no longer exist ${result.removed === 1 ? "was" : "were"} removed.` : "No links point to missing games.");
  });

  return (
    <>
      {confirmation.dialog}
      <div className="section-heading">
        <div>
          <h2>Duplicate games</h2>
          <p>Games with the same title, usually left from older scans. Merging keeps your decisions and moves files, releases, covers and save data to one game.</p>
        </div>
        <button className="secondary" disabled={busy === "links"} onClick={() => void cleanLinks()}>Remove broken file links</button>
      </div>
      <LiveRegion>{message && <p className="notice">{message}</p>}</LiveRegion>
      {!groups.length ? <Empty title="No duplicate games" text="Every title in the catalog is one game." /> : (
        <>
          <p className="capability-note">{`${countOf(groups.length, "title", "titles")} with ${formatNumber(groups.reduce((total, group) => total + group.games.length, 0))} game records.`}</p>
          <div className="simple-list duplicate-list">
            {groups.map((group) => {
              const result = previews[group.titleKey];
              return (
                <article key={group.titleKey}>
                  <span>
                    <b data-l10n="off">{group.title}</b>
                    <small>{group.games.map((game) => `${game.id === group.suggestedSurvivorId ? "Keeps" : "Merges"} · ${countOf(game.artifacts, "file", "files")}${game.platforms.length ? ` · ${game.platforms.map(platformName).join(", ")}` : ""}${game.manualClaims ? " · your edits" : ""}${game.onWishlist ? " · wishlist" : ""}`).join("  |  ")}</small>
                    {result && <small className="merge-preview">
                      {`${countOf(result.artifacts, "file", "files")}, ${countOf(result.releases, "release", "releases")}, ${countOf(result.artwork, "cover", "covers")} and ${countOf(result.saveData, "save", "saves")} move.`}
                      {result.notes.map((note) => <span key={note}> {note}</span>)}
                      {result.conflicts.map((conflict) => <strong key={conflict} className="merge-conflict"> {conflict}</strong>)}
                    </small>}
                  </span>
                  {!result
                    ? <button disabled={busy === group.titleKey} onClick={() => void preview(group)}>Preview merge</button>
                    : <button className="primary" disabled={busy === group.titleKey || result.conflicts.length > 0} onClick={() => merge(group)}>Merge</button>}
                </article>
              );
            })}
          </div>
        </>
      )}
      {merges.length > 0 && (
        <section className="detail-section">
          <h3>Recent merges</h3>
          <div className="simple-list duplicate-list">
            {merges.map((item) => (
              <article key={item.id}>
                <span>
                  <b data-l10n="off">{item.title}</b>
                  <small>{`${countOf(item.mergedIds.length + 1, "game", "games")} · ${formatDateTime(item.createdAt)}`}{item.undoneAt ? ` · undone ${formatDateTime(item.undoneAt)}` : ""}</small>
                </span>
                {!item.undoneAt && <button className="secondary" disabled={busy === item.id} onClick={() => void undo(item)}>Undo</button>}
              </article>
            ))}
          </div>
        </section>
      )}
    </>
  );
}
