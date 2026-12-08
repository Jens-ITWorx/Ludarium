import { useEffect, useState } from "react";
import { countOf, formatDateTime } from "../../i18n/format";
import { api, platformName } from "../../api/client";
import type { RomMove, RomOrganisationPlan, RomPlatformSummary, RomReview } from "../../api/types";
import { Empty, LoadFailure, Loading } from "../../components/Overlay";

/** Long consoles show this many rows at first; the rest follow on request. */
const pageSize = 100;

/**
 * ADR 0101 phase 1: the proposal for a tidy roms folder, per console. Read-only. Nothing moves, and there
 * is deliberately no approve button: moving files needs an approval step in a later release.
 */
export function LibraryOrganisation() {
  const [plan, setPlan] = useState<RomOrganisationPlan | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); setLoadError("");
    api<RomOrganisationPlan>("/system/rom-organisation/plan", { signal: controller.signal })
      .then((loaded) => { if (!controller.signal.aborted) setPlan(loaded); })
      .catch((error) => { if (!controller.signal.aborted) setLoadError(error instanceof Error ? error.message : "The organisation plan could not be loaded."); });
    return () => controller.abort();
  }, [reloadVersion]);
  if (loadError && !plan) return <LoadFailure title="The organisation plan couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!plan) return <Loading />;

  const leftAlone = plan.review.filter((entry) => entry.platform === null || !plan.summary.some((item) => item.platform === entry.platform && item.libraryId === entry.libraryId));
  const moving = plan.summary.reduce((total, item) => total + item.moves, 0);
  const reviewing = plan.summary.reduce((total, item) => total + item.review, 0);
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Library organisation</h2>
          <p>How the roms folder would look with one folder per game, named after the game, inside each console folder. Console folders keep their names and files keep theirs.</p>
        </div>
        <button className="secondary" onClick={() => setReloadVersion((value) => value + 1)}>Check again</button>
      </div>
      <p className="notice">Nothing moves yet. This is a proposal only; moving files will need your approval in a later release.</p>
      {!plan.summary.length ? <Empty title="No console folders found" text="Ludarium has not catalogued any files under roms/ yet. Scan the games library first." /> : (
        <>
          <p className="capability-note">
            {moving || reviewing
              ? `${countOf(moving, "file", "files")} would move and ${countOf(reviewing, "file", "files")} would stay for review, across ${countOf(plan.summary.length, "console", "consoles")}.`
              : "Every console folder is already in order."}
            {` Plan ${plan.digest.slice(0, 12)}, made ${formatDateTime(plan.generatedAt)}.`}
          </p>
          {plan.summary.map((item) => (
            <ConsolePlan key={`${item.libraryId}:${item.platform}`} summary={item}
              moves={plan.moves.filter((move) => move.platform === item.platform && move.libraryId === item.libraryId)}
              review={plan.review.filter((entry) => entry.platform === item.platform && entry.libraryId === item.libraryId)} />
          ))}
        </>
      )}
      {leftAlone.length > 0 && (
        <section className="detail-section">
          <h3>Left alone</h3>
          <ul className="organiser-list">
            {leftAlone.map((entry) => (
              <li key={`${entry.libraryId}:${entry.folder}`}>
                <code data-l10n="off">{entry.folder}</code>
                <small>{`${entry.reason} ${countOf(entry.fileCount, "file", "files")}.`}</small>
              </li>
            ))}
          </ul>
        </section>
      )}
    </>
  );
}

function ConsolePlan({ summary, moves, review }: { summary: RomPlatformSummary; moves: RomMove[]; review: RomReview[] }) {
  // Large consoles hold thousands of rows; they are only rendered once the console is opened.
  const [open, setOpen] = useState(false);
  const [shownMoves, setShownMoves] = useState(pageSize);
  const [shownReview, setShownReview] = useState(pageSize);
  const state = summary.moves === 0 && summary.review === 0 ? "already in order"
    : [summary.moves ? `${countOf(summary.moves, "file", "files")} would move` : "", summary.review ? `${countOf(summary.review, "file", "files")} for review` : ""].filter(Boolean).join(" · ");
  return (
    <details className="organiser-console" onToggle={(event) => setOpen(event.currentTarget.open)}>
      <summary>
        <b>{platformName(summary.platform)}</b>
        <small data-l10n="off">{`roms/${summary.consoleFolder}`}</small>
        <small>{`${countOf(summary.files, "file", "files")} · ${state}`}</small>
      </summary>
      {open && (
        <>
          {moves.length > 0 && (
            <>
              <h4>Would move</h4>
              <ul className="organiser-list" aria-label={`Moves for ${platformName(summary.platform)}`}>
                {moves.slice(0, shownMoves).map((move) => (
                  <li key={move.artifactId}>
                    <code data-l10n="off">{move.from}</code>
                    <code data-l10n="off"><span className="organiser-arrow" aria-label="to">→ </span>{move.to}</code>
                    <small>{move.reason}</small>
                  </li>
                ))}
              </ul>
              {moves.length > shownMoves && <button className="secondary organiser-more" onClick={() => setShownMoves((value) => value + pageSize)}>{`Show ${countOf(Math.min(pageSize, moves.length - shownMoves), "more move", "more moves")}`}</button>}
            </>
          )}
          {review.length > 0 && (
            <>
              <h4>Stays for review</h4>
              <ul className="organiser-list" aria-label={`Review for ${platformName(summary.platform)}`}>
                {review.slice(0, shownReview).map((entry) => (
                  <li key={`${entry.folder}:${entry.files[0]?.artifactId ?? entry.reason}`}>
                    <code data-l10n="off">{entry.files.length === 1 ? entry.files[0].path : entry.folder}</code>
                    <small>{entry.reason}{entry.fileCount > 1 ? ` ${countOf(entry.fileCount, "file", "files")}.` : ""}</small>
                  </li>
                ))}
              </ul>
              {review.length > shownReview && <button className="secondary organiser-more" onClick={() => setShownReview((value) => value + pageSize)}>{`Show ${countOf(Math.min(pageSize, review.length - shownReview), "more entry", "more entries")}`}</button>}
            </>
          )}
          {moves.length === 0 && review.length === 0 && <p className="capability-note organiser-more">Every file is already in its title folder.</p>}
        </>
      )}
    </details>
  );
}
