import { useEffect, useRef, useState } from "react";
import { api, bytes, platformName } from "../../api/client";
import type {
  Finding,
  HealthData,
  Page,
  Review,
  ReviewGroup,
  ReviewGroupPreview,
  ReviewOperationSummary,
  Status,
} from "../../api/types";
import { Empty, LiveRegion, LoadFailure, Overlay, Skeleton } from "../../components/Overlay";
import { href } from "../../app/routes";
import { useConfirm } from "../../components/ConfirmDialog";
import { countOf, formatDateTime, formatNumber, plural } from "../../i18n/format";
type Item = {
  id: string;
  kind: "review" | "finding" | "summary";
  category: string;
  title: string;
  why: string;
  severity: string;
  review?: Review;
  finding?: Finding;
  count?: number;
  group?: ReviewGroup;
  sourceState?: ReviewStateName;
};
type UndoState = { id: string; kind: "operation" | "resolution"; message: string };
type LoadErrorState = { category: string; message: string };
type ReviewStateName = "Open" | "Deferred" | "Resolved";
const reviewPrefixLimit = 200;
const groupsPerPage = 50;
const categories = [
  ["all", "All"],
  ["decisions", "Needs action"],
  ["findings", "Findings"],
  ["incomplete", "Missing or incomplete"],
  ["changed", "Changed or damaged"],
  ["unknown", "Unknown"],
  ["duplicates", "Duplicate space"],
  ["deferred", "Deferred"],
  ["resolved", "Resolved history"],
];
export function Attention({
  section,
  refreshStatus,
}: {
  section: string;
  refreshStatus: () => void;
}) {
  const [reviews, setReviews] = useState<Page<Review> | null>(null);
  const [health, setHealth] = useState<HealthData | null>(null);
  const [status, setStatus] = useState<Status | null>(null);
  const [reviewGroups, setReviewGroups] = useState<ReviewGroup[]>([]);
  const [reviewGroupTotal, setReviewGroupTotal] = useState(0);
  const [loadedCategory, setLoadedCategory] = useState<string | null>(null);
  const [selected, setSelected] = useState<Item | null>(null);
  const [undo, setUndo] = useState<UndoState | null>(null);
  const [query, setQuery] = useState("");
  const [libraryFilter, setLibraryFilter] = useState("all");
  const [platformFilter, setPlatformFilter] = useState("all");
  const [severityFilter, setSeverityFilter] = useState("all");
  const [ageFilter, setAgeFilter] = useState("all");
  const [priorityOrder, setPriorityOrder] = useState("recommended");
  const [grouping, setGrouping] = useState<"Title" | "Folder">("Title");
  const [includeDisabled, setIncludeDisabled] = useState(false);
  const [scope, setScope] = useState<ReviewGroupPreview | null>(null);
  const [operations, setOperations] = useState<ReviewOperationSummary[] | null>(null);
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
  const [loadError, setLoadError] = useState<LoadErrorState | null>(null);
  const [actionError, setActionError] = useState("");
  const [actionBusy, setActionBusy] = useState(false);
  const [reloadVersion, setReloadVersion] = useState(0);
  const trigger = useRef<HTMLElement | null>(null);
  const confirmation = useConfirm();
  const resolveNote = useRef<HTMLTextAreaElement>(null);
  const activeCategory = useRef<HTMLAnchorElement | null>(null);
  const currentCategory = useRef("");
  const loadGeneration = useRef(0);
  const category = categories.some((x) => x[0] === section) ? section : "decisions";
  currentCategory.current = category;
  const reviewState = stateForCategory(category);
  const openView = reviewState === "Open";
  const requestedGroupCategory = !openView ? null
    : category === "decisions" ? "actionable"
      : ["all", "findings"].includes(category) ? category === "findings" ? "findings" : null
        : category;
  const load = async (requestedCategory: string, signal?: AbortSignal) => {
    if (currentCategory.current !== requestedCategory) return;
    const generation = ++loadGeneration.current;
    const requestedState = stateForCategory(requestedCategory);
    if (currentCategory.current === requestedCategory) setLoadError(null);
    try {
      const contextRequest = Promise.allSettled([
        Promise.resolve().then(() => api<HealthData>("/system/health", { signal })),
        Promise.resolve().then(() => api<Status>("/system/status", { signal })),
      ]);
      const since = ageFilter === "day" ? new Date(Date.now() - 86_400_000).toISOString()
        : ageFilter === "week" ? new Date(Date.now() - 7 * 86_400_000).toISOString()
          : ageFilter === "month" ? new Date(Date.now() - 30 * 86_400_000).toISOString() : "";
      const groupParameters = new URLSearchParams({ state: requestedState, page: String(page), pageSize: String(groupsPerPage) });
      if (requestedGroupCategory) groupParameters.set("category", requestedGroupCategory);
      if (query.trim()) groupParameters.set("q", query.trim());
      if (libraryFilter !== "all") groupParameters.set("library", libraryFilter);
      if (platformFilter !== "all") groupParameters.set("platform", platformFilter);
      if (severityFilter !== "all") groupParameters.set("severity", severityFilter);
      if (since) groupParameters.set("since", since);
      groupParameters.set("order", priorityOrder === "impact" ? "Impact" : priorityOrder === "newest" ? "Newest" : "Recommended");
      groupParameters.set("grouping", grouping);
      if (includeDisabled) groupParameters.set("includeDisabled", "true");
      const [r, groups] = await Promise.all([
      api<Page<Review>>(
        `/review-items?state=${requestedState}&page=1&pageSize=${reviewPrefixLimit}`,
        { signal },
      ),
      api<Page<ReviewGroup>>(`/review-group-items?${groupParameters}`, { signal }),
      ]);
      if (signal?.aborted || currentCategory.current !== requestedCategory || loadGeneration.current !== generation) return;
      // A partial or older server can omit an empty page's items; the view treats that as empty
      // rather than throwing while it renders.
      setReviews({ ...r, items: r.items ?? [], total: r.total ?? 0 });
      setReviewGroups(groups.items ?? []);
      setReviewGroupTotal(groups.total ?? 0);
      setLoadedCategory(requestedCategory);
      void contextRequest.then(([healthResult, statusResult]) => {
        if (signal?.aborted || currentCategory.current !== requestedCategory || loadGeneration.current !== generation) return;
        if (healthResult.status === "fulfilled") setHealth(healthResult.value);
        if (statusResult.status === "fulfilled") setStatus(statusResult.value);
        if (healthResult.status === "rejected" || statusResult.status === "rejected")
          setLoadError({ category: requestedCategory, message: "Supporting health totals could not be refreshed. Review groups remain complete and actionable." });
      });
    } catch (error) {
      if (!signal?.aborted && currentCategory.current === requestedCategory && loadGeneration.current === generation) {
        setLoadError({ category: requestedCategory, message: error instanceof Error ? error.message : "Attention items could not be loaded." });
      }
    }
  };
  useEffect(() => setPage(1), [category]);
  useEffect(() => {
    const controller = new AbortController();
    setLoadedCategory(null);
    setReviews(null);
    setReviewGroups([]);
    setReviewGroupTotal(0);
    setHealth(null);
    setStatus(null);
    setSelected(null);
    setActionError("");
    trigger.current = null;
    void load(category, controller.signal);
    return () => controller.abort();
  }, [category, query, libraryFilter, platformFilter, severityFilter, ageFilter, priorityOrder, grouping, includeDisabled, page, reloadVersion]);
  // The exact scope of a selected group is shown before any decision is offered.
  const selectedIds = selected?.group?.reviewIds;
  useEffect(() => {
    setScope(null);
    if (!selectedIds?.length) return;
    const controller = new AbortController();
    // The scope is supporting detail: a failed preview never blocks the decision itself.
    Promise.resolve()
      .then(() => api<ReviewGroupPreview>("/review-groups/preview", { method: "POST", body: JSON.stringify({ ids: selectedIds }), signal: controller.signal }))
      .then((preview) => { if (!controller.signal.aborted) setScope(preview); }).catch(() => undefined);
    return () => controller.abort();
  }, [selectedIds]);
  async function loadOperations() {
    try { setOperations(await api<ReviewOperationSummary[]>("/review-operations?limit=20")); }
    catch { setOperations([]); }
  }
  async function undoOperation(id: string) {
    await performAction(async () => {
      await api(`/review-operations/${id}/undo`, { method: "POST" });
      if (undo?.id === id) setUndo(null);
      await Promise.all([load(category), loadOperations()]);
      refreshStatus();
    });
  }
  useEffect(() => {
    activeCategory.current?.scrollIntoView?.({ block: "nearest", inline: "center" });
  }, [category, reviews]);
  const currentLoadError = loadError?.category === category ? loadError.message : "";
  const heading = (count?: string) => <header className="page-heading">
    <div>
      <h1>Attention</h1>
      <p>
        One prioritized inbox for decisions, missing files, integrity
        changes and unknown content.
      </p>
    </div>
    {count && <span className="attention-count">{count}</span>}
  </header>;
  if (loadedCategory !== category || !reviews) {
    return <>
      {heading()}
      {currentLoadError
        ? <LoadFailure title="Attention couldn’t be loaded" text={currentLoadError} onRetry={() => setReloadVersion((value) => value + 1)} />
        : <Skeleton variant="rows" count={5} />}
    </>;
  }
  const reviewsById = new Map(reviews.items.map((review) => [review.id, review]));
  const visibleReviews: Item[] = reviewGroups.map((group) => ({
    id: group.key,
    kind: "review",
    category: group.category,
    title: group.totalCount && group.totalCount > group.count
      ? `${formatNumber(group.count)} of ${formatNumber(group.totalCount)} items · ${plainReason(group.reason)}`
      : `${countOf(group.count, "item", "items")} · ${plainReason(group.reason)}`,
    why: `${group.pathPattern} · ${group.recommendedAction}`,
    severity: group.severity,
    review: group.count === 1 ? reviewsById.get(group.reviewIds[0]) : undefined,
    count: group.count,
    group,
    sourceState: reviewState,
  }));
  let items: Item[] = category === "resolved" || category === "deferred"
    ? [...visibleReviews]
    : [
        ...visibleReviews,
        ...(health?.recentFindings ?? [])
          .map((f) => ({
            id: f.id,
            kind: "finding" as const,
            category: categorize(f.category + " " + f.message),
            title: plainFinding(f),
            why: f.message,
            severity: f.severity,
            finding: f,
          })),
      ];
  if (openView && status?.unknownArtifacts)
    items.unshift({
      id: "unknown-summary",
      kind: "summary",
      category: "unknown",
      title: `${countOf(status.unknownArtifacts, "file is", "files are")} not identified yet`,
      why: "They remain safely inventoried. Review only when identification matters to you.",
      severity: "Notice",
    });
  if (openView && status?.duplicateBytes)
    items.unshift({
      id: "duplicate-summary",
      kind: "summary",
      category: "duplicates",
      title: `${bytes(status.duplicateBytes)} may be duplicate storage`,
      why: "Only exact content identities are counted. No files will be removed automatically.",
      severity: "Notice",
    });
  if (openView) {
    if (category === "decisions")
      items = items.filter((item) => item.kind === "review" && !["unknown", "duplicates"].includes(item.category));
    else if (category === "findings")
      items = items.filter((item) => item.kind === "finding");
    else if (category !== "all")
      items = items.filter((item) => item.category === category);
  }
  const libraries = [...new Set(reviewGroups.flatMap((group) => group.library ? [group.library] : []))].sort();
  const platforms = [...new Set(reviewGroups.flatMap((group) => group.platform ? [group.platform] : []))].sort();
  const normalizedQuery = query.trim().toLocaleLowerCase();
  const filteredItems = items.filter((item) => {
    const group = item.group;
    if (libraryFilter !== "all" && group?.library !== libraryFilter) return false;
    if (platformFilter !== "all" && group?.platform !== platformFilter) return false;
    if (severityFilter !== "all" && item.severity !== severityFilter) return false;
    // Age is filtered by the server (on each group's newest record); checking the oldest record here
    // as well hid groups that had recent activity but began before the cut-off.
    return !normalizedQuery || `${item.title} ${item.why} ${group?.library ?? ""} ${group?.platform ?? ""}`.toLocaleLowerCase().includes(normalizedQuery);
  }).toSorted((left, right) => {
    if (priorityOrder === "impact") return (right.group?.estimatedBytes ?? 0) - (left.group?.estimatedBytes ?? 0) || (right.count ?? 1) - (left.count ?? 1);
    if (priorityOrder === "newest") return new Date(right.group?.newestAt ?? 0).getTime() - new Date(left.group?.newestAt ?? 0).getTime();
    const severity = { Critical: 4, Warning: 3, Notice: 2, Info: 1 } as Record<string, number>;
    return (severity[right.severity] ?? 0) - (severity[left.severity] ?? 0) || (right.group?.estimatedBytes ?? 0) - (left.group?.estimatedBytes ?? 0) || (right.count ?? 1) - (left.count ?? 1);
  });
  const pageCount = Math.max(1, Math.ceil(reviewGroupTotal / groupsPerPage));
  const currentPage = Math.min(page, pageCount);
  const grouped = filteredItems;
  const hasActiveFilters = Boolean(
    query ||
    libraryFilter !== "all" ||
    platformFilter !== "all" ||
    severityFilter !== "all" ||
    ageFilter !== "all",
  );
  const groupedRecordsMissing = reviewGroups.length === 0 && reviews.total > 0;
  const emptyTitle = hasActiveFilters
      ? "No matching items"
      : category === "deferred"
        ? "Nothing deferred"
        : category === "resolved"
          ? "No resolved decisions yet"
          : category === "decisions"
            ? "No actions waiting"
            : "Nothing in this view";
  const emptyText = groupedRecordsMissing && !hasActiveFilters
    ? "Review records exist for this state, but no grouped cause was returned. Reload before concluding that this state is empty."
    : hasActiveFilters
      ? "Clear or adjust the active filters to see more archive evidence."
      : category === "deferred"
        ? "Decisions you postpone stay available here until you return them to Needs action."
        : category === "resolved"
          ? "Completed decisions will appear here as exact, safely reopenable groups."
          : category === "decisions"
            ? "There are no prioritized decisions, missing groups or integrity changes waiting for you."
            : "Your current category and filters contain no matching archive evidence.";
  const selectedResolution = selected?.group?.resolution || selected?.review?.resolution || null;
  const visibleReviewRecords = grouped.reduce((total, item) => total + (item.kind === "review" ? item.count ?? 1 : 0), 0);
  const visibleFindings = grouped.filter((item) => item.kind === "finding").length;
  const visibleSummaries = grouped.filter((item) => item.kind === "summary").length;
  async function defer(item: Item) {
    if (!item.group) throw new Error("This review group is no longer available. Reload Attention before acting.");
    const result = await api<{ id: string }>("/review-groups/defer", {
      method: "POST",
      body: JSON.stringify({ ids: item.group.reviewIds, expectedCount: item.group.count, resolution: "Deferred exact review group" }),
    });
    setUndo({ id: result.id, kind: "operation", message: "Decision deferred." });
    setSelected(null);
    await load(category);
    refreshStatus();
  }
  async function reopen(item: Item) {
    if (!item.group || (item.sourceState !== "Deferred" && item.sourceState !== "Resolved")) {
      throw new Error("This review group is no longer available in a reopenable state. Reload Attention before acting.");
    }
    const result = await api<{ id: string }>("/review-groups/reopen", {
      method: "POST",
      body: JSON.stringify({
        ids: item.group.reviewIds,
        expectedCount: item.group.count,
        sourceState: item.sourceState,
        resolution: "Returned exact review group to Needs action",
      }),
    });
    setUndo({ id: result.id, kind: "operation", message: "Decision returned to Needs action." });
    setSelected(null);
    await load(category);
    refreshStatus();
  }
  async function resolveGroup(item: Item, note: string) {
    if (!item.group) throw new Error("This review group is no longer available. Reload Attention before acting.");
    const result = await api<{ id: string }>("/review-groups/resolve", {
      method: "POST",
      body: JSON.stringify({
        ids: item.group.reviewIds,
        expectedCount: item.group.count,
        // The server requires a resolution; an operator who adds no note still leaves a clear record.
        resolution: note.trim() || "Resolved exact review group after operator review",
      }),
    });
    setUndo({ id: result.id, kind: "operation", message: "Decision resolved." });
    setSelected(null);
    await load(category);
    refreshStatus();
  }
  function confirmResolve(item: Item) {
    if (!item.group) return;
    const count = item.group.count;
    confirmation.confirm({
      title: "Resolve this group?",
      body: <>
        <p>{count === 1
          ? "The review record in this group moves to Resolved history. Nothing in your source library is changed."
          : `All ${formatNumber(count)} review records in this group move to Resolved history. Nothing in your source library is changed.`}</p>
        <label className="field confirm-note">
          <span>Note (optional)</span>
          <textarea ref={resolveNote} maxLength={500} rows={3} placeholder="What did you check or decide?" />
        </label>
        <small>You can undo this right after, or reopen the group later from Resolved history.</small>
      </>,
      confirmLabel: "Resolve group",
      onConfirm: () => resolveGroup(item, resolveNote.current?.value ?? ""),
    });
  }
  async function applyBulkAction(item: Item, action: "ClassifySupportContent" | "AcceptPlatform" | "ExcludeFolderPattern") {
    if (!item.group) return;
    const result = await api<{ id: string }>("/review-groups/apply", {
      method: "POST",
      body: JSON.stringify({
        ids: item.group.reviewIds,
        expectedCount: item.group.count,
        action,
        platform: action === "AcceptPlatform" ? item.group.platform : null,
        pathPattern: action === "ExcludeFolderPattern" ? item.group.pathPattern : null,
      }),
    });
    setUndo({ id: result.id, kind: "operation", message: "Decision applied." });
    setSelected(null);
    await load(category);
    refreshStatus();
  }
  async function performAction(action: () => Promise<void>) {
    if (actionBusy) return;
    setActionBusy(true);
    setActionError("");
    try { await action(); }
    catch (error) { setActionError(error instanceof Error ? error.message : "The action could not be completed."); }
    finally { setActionBusy(false); }
  }
  async function undoLastAction() {
    if (!undo) return;
    await performAction(async () => {
      const endpoint = undo.kind === "operation"
        ? `/review-operations/${undo.id}/undo`
        : `/resolutions/${undo.id}/undo`;
      await api(endpoint, { method: "POST" });
      setUndo(null);
      await load(category);
      refreshStatus();
    });
  }
  return (
    <>
      {heading(category === "deferred"
        ? `${formatNumber(reviews.total)} deferred · ${formatNumber(grouped.length)} shown`
        : category === "resolved"
          ? `${formatNumber(reviews.total)} resolved · ${formatNumber(grouped.length)} shown`
          : `${countOf(visibleReviewRecords, "review record", "review records")} · ${countOf(visibleFindings, "finding", "findings")} · ${countOf(visibleSummaries, "summary", "summaries")}`)}
      {health?.worker?.state === "Stalled" && (
        <div className="operation-load-warning" role="status">
          <span><strong>Background work is stalled.</strong> No progress since {health.worker.lastProgressAt ? formatDateTime(health.worker.lastProgressAt) : "start-up"} ({health.worker.activity}). Scans, hashing and backups wait until it recovers; restart Ludarium if this persists.</span>
        </div>
      )}
      {(health?.disk?.state === "Low" || health?.disk?.state === "Critical") && (
        <div className="operation-load-warning" role="status">
          <span>
            <strong>{health.disk.state === "Critical" ? "Disk space is critically low." : "Disk space is low."}</strong>{" "}
            {health.disk.volumes.filter((volume) => volume.state === "Low" || volume.state === "Critical").map((volume) => (
              <span key={volume.name}><span>{volume.name}</span>: {bytes(volume.freeBytes ?? 0)} · </span>
            ))}
            {health.disk.state === "Critical" ? "Nightly scans and hashing wait until there is room. The database stops when the disk is full." : "The database stops when the disk is full, so free up space on the server."}
          </span>
        </div>
      )}
      <nav className="filter-tabs" aria-label="Attention categories">
        {categories.map(([id, label]) => (
          <a
            className={category === id ? "active" : ""}
            aria-current={category === id ? "page" : undefined}
            ref={category === id ? activeCategory : undefined}
            href={`#Attention?view=${id}`}
            key={id}
          >
            {label}
          </a>
        ))}
      </nav>
      <button ref={filterTrigger} className="mobile-filter-trigger secondary attention-filter-trigger" aria-expanded={filtersOpen} aria-controls="attention-filters" onClick={() => setFiltersOpen((value) => !value)}>
        {filtersOpen ? "Close filters" : "Filters"}
      </button>
      <div id="attention-filters" className={`attention-filters ${filtersOpen ? "mobile-open" : ""}`} aria-label="Filter attention items">
        <label className="field"><span>Search</span><input value={query} onChange={(event) => { setQuery(event.target.value); setPage(1); }} placeholder="Cause, path or action" /></label>
        <label className="field"><span>Library</span><select value={libraryFilter} onChange={(event) => { setLibraryFilter(event.target.value); setPage(1); }}><option value="all">All libraries</option>{libraries.map((value) => <option data-l10n="off" key={value}>{value}</option>)}</select></label>
        <label className="field"><span>Platform</span><select value={platformFilter} onChange={(event) => { setPlatformFilter(event.target.value); setPage(1); }}><option value="all">All platforms</option>{platforms.map((value) => <option value={value} key={value}>{platformName(value)}</option>)}</select></label>
        <label className="field"><span>Severity</span><select value={severityFilter} onChange={(event) => { setSeverityFilter(event.target.value); setPage(1); }}><option value="all">All severities</option>{["Critical", "Warning", "Notice"].map((value) => <option key={value}>{value}</option>)}</select></label>
        <label className="field"><span>Age</span><select value={ageFilter} onChange={(event) => { setAgeFilter(event.target.value); setPage(1); }}><option value="all">Any age</option><option value="day">Last 24 hours</option><option value="week">Last 7 days</option><option value="month">Last 30 days</option></select></label>
        <label className="field"><span>Prioritize</span><select value={priorityOrder} onChange={(event) => { setPriorityOrder(event.target.value); setPage(1); }}><option value="recommended">Recommended first</option><option value="impact">Largest storage impact</option><option value="newest">Most recent</option></select></label>
        <label className="field"><span>Group by</span><select value={grouping} onChange={(event) => { setGrouping(event.target.value as "Title" | "Folder"); setPage(1); }}><option value="Title">Title folder</option><option value="Folder">Exact folder</option></select></label>
        <label className="choice compact-choice"><input type="checkbox" checked={includeDisabled} onChange={(event) => { setIncludeDisabled(event.target.checked); setPage(1); }} /><span><b>Include disabled libraries</b></span></label>
      </div>
      {hasActiveFilters && <div className="filter-chips" aria-label="Active attention filters">
        {query && <button onClick={() => { setQuery(""); setPage(1); }}><span>Search:</span> <span data-l10n="off">{query}</span> <span aria-hidden="true">×</span></button>}
        {libraryFilter !== "all" && <button onClick={() => { setLibraryFilter("all"); setPage(1); }}><span data-l10n="off">{libraryFilter}</span> <span aria-hidden="true">×</span></button>}
        {platformFilter !== "all" && <button onClick={() => { setPlatformFilter("all"); setPage(1); }}>{platformName(platformFilter)} <span aria-hidden="true">×</span></button>}
        {severityFilter !== "all" && <button onClick={() => { setSeverityFilter("all"); setPage(1); }}>{severityFilter} <span aria-hidden="true">×</span></button>}
        {ageFilter !== "all" && <button onClick={() => { setAgeFilter("all"); setPage(1); }}>Age filter <span aria-hidden="true">×</span></button>}
        <button className="reset" onClick={() => { setQuery(""); setLibraryFilter("all"); setPlatformFilter("all"); setSeverityFilter("all"); setAgeFilter("all"); setPage(1); }}>Reset filters</button>
      </div>}
      {/* Mounted before the first decision so the confirmation is announced when it appears. */}
      <LiveRegion>
        {undo && (
          <div className="undo on-dark">
            <span>{undo.message}</span>
            <button disabled={actionBusy} onClick={() => void undoLastAction()}>{actionBusy ? "Undoing…" : "Undo"}</button>
          </div>
        )}
      </LiveRegion>
      {currentLoadError && (
        <div className="operation-load-warning" role="alert"><span><strong>Attention may be out of date.</strong> {currentLoadError}</span><button className="secondary compact" onClick={() => setReloadVersion((value) => value + 1)}>Try again</button></div>
      )}
      {actionError && !selected && <div className="operation-load-warning" role="alert"><span><strong>Attention action failed.</strong> {actionError}</span></div>}
      {openView && (
        <><section className="attention-workbench-summary" aria-label="Review workflow summary">
          <span><b>{formatNumber(reviewGroupTotal)}</b><small>{plural(reviewGroupTotal, "grouped cause", "grouped causes")}</small></span>
          <span><b>{status ? formatNumber(status.criticalFindings) : "—"}</b><small>{status?.criticalFindings ? plural(status.criticalFindings, "critical finding", "critical findings") : "no critical findings"}</small></span>
          <span><b>{formatNumber(grouped.length)}</b><small>shown in this view</small></span>
          <p>Related evidence is grouped before any action is offered, so a decision stays scoped, reversible and understandable.</p>
        </section></>
      )}
      <p className="attention-result-limit">
        <strong>Complete filtered view.</strong>{" "}
        {`${countOf(reviews.total, "review record", "review records")} in ${countOf(reviewGroupTotal, "grouped cause", "grouped causes")}.`}
      </p>
      {!grouped.length ? (
        <Empty
          title={emptyTitle}
          text={emptyText}
          visual="attention"
        />
      ) : (
        <div className="attention-list">
          {grouped.map((item) => (
            <button
              key={`${item.kind}-${item.id}`}
              onClick={(e) => {
                trigger.current = e.currentTarget;
                setSelected(item);
              }}
            >
              <i className={`priority ${tone(item.severity)}`} aria-hidden="true" />
              <span>
                <span className={`severity-pill ${tone(item.severity)}`}>{severityLabel(item.severity)}</span>
                <b>{item.title}</b>
                {/* A finding's heading is its first sentence, so a single-sentence cause was
                    printed twice, one line under the other. The detail appears when it adds
                    something the heading does not already say. */}
                {item.why && !item.title.includes(item.why.replace(/\.\s*$/, "")) && <small>{item.why}</small>}
              </span>
              <em>{categoryLabel(item.category)}</em>
              <strong>{item.kind === "finding" ? "Inspect" : item.kind === "summary" ? "Verify" : category === "deferred" ? "Reopen" : category === "resolved" ? "History" : "Review"}</strong>
            </button>
          ))}
        </div>
      )}
      <details className="operation-history" onToggle={(event) => { if ((event.currentTarget as HTMLDetailsElement).open && operations === null) void loadOperations(); }}>
        <summary>Recent bulk decisions</summary>
        {operations === null ? <p className="capability-note">Loading…</p> : !operations.length ? <p className="capability-note">No bulk decisions yet.</p> : (
          <ul>
            {operations.map((operation) => (
              <li key={operation.id}>
                <span>
                  <b data-l10n="off">{operation.scopePattern ?? operation.resolution}</b>
                  <small>{`${countOf(operation.reviews, "review", "reviews")} · ${formatDateTime(operation.createdAt)}`}{operation.undoneAt ? ` · undone ${formatDateTime(operation.undoneAt)}` : ""}</small>
                </span>
                {!operation.undoneAt && <button className="secondary compact" disabled={actionBusy} onClick={() => void undoOperation(operation.id)}>Undo</button>}
              </li>
            ))}
          </ul>
        )}
      </details>
      {pageCount > 1 && (
        <div className="pager" aria-label="Attention result pages">
          <button disabled={currentPage === 1} onClick={() => setPage((value) => Math.max(1, value - 1))}>Previous</button>
          <span>{`Page ${formatNumber(currentPage)} of ${formatNumber(pageCount)} · ${countOf(reviewGroupTotal, "grouped cause", "grouped causes")}`}</span>
          <button disabled={currentPage === pageCount} onClick={() => setPage((value) => Math.min(pageCount, value + 1))}>Next</button>
        </div>
      )}
      {selected && (
        <Overlay
          title={selected.title}
          onClose={() => setSelected(null)}
          returnFocus={trigger.current}
        >
          {confirmation.dialog}
          <span className={`status-pill ${tone(selected.severity)}`}>
            {severityLabel(selected.severity)}
          </span>
          <section className="detail-section">
            <h3>Why this matters</h3>
            <p>{selected.why}</p>
          </section>
          <section className="detail-section">
            <h3>{selected.kind === "review" ? "Recommended action" : "What to inspect"}</h3>
            <p>
              {selected.review || selected.group
                ? selected.group
                  ? selected.group.recommendedAction
                  : category === "resolved"
                    ? "Reopen this decision only when it needs operator attention again."
                    : "Review the available context, then decide now or defer it for later."
                : "Inspect the affected library or file. Ludarium will never change source content automatically."}
            </p>
            {selected.group && <small>{selected.group.totalCount && selected.group.totalCount > selected.group.count
              ? `This action is restricted to ${formatNumber(selected.group.count)} of ${formatNumber(selected.group.totalCount)} identifiers in this preview. The remaining group stays available for a later exact operation.`
              : `This action is restricted to the ${countOf(selected.group.count, "identifier", "identifiers")} in this preview. If any reviewed identifier changes, the operation is rejected and must be reloaded.`}</small>}
          </section>
          {selected.group && <section className="detail-section review-scope" aria-live="polite">
            <h3>Scope of this decision</h3>
            {!scope ? <p className="capability-note">Checking the exact scope…</p> : <>
              <p>{`${countOf(scope.reviews, "review", "reviews")} · ${countOf(scope.artifacts, "file", "files")} · ${bytes(scope.bytes)}`}{scope.libraries.length ? ` · ${scope.libraries.join(", ")}` : ""}{scope.platforms.length ? ` · ${scope.platforms.map(platformName).join(", ")}` : ""}</p>
              {scope.samplePaths.length > 0 && <ul className="scope-paths">{scope.samplePaths.map((path) => <li key={path} data-l10n="off">{path}</li>)}</ul>}
              {scope.artifacts > scope.samplePaths.length && <small>{`and ${formatNumber(scope.artifacts - scope.samplePaths.length)} more`}</small>}
            </>}
          </section>}
          {category === "resolved" && (selected.group || selected.review) && <section className="detail-section attention-resolution">
            <h3>Recorded outcome</h3>
            <p data-l10n={selectedResolution ? "off" : undefined}>{selectedResolution || "Resolved without a single shared recorded note."}</p>
            <small>{selected.group?.resolvedAt || selected.review?.resolvedAt ? `Resolved ${formatDateTime((selected.group?.resolvedAt || selected.review?.resolvedAt)!)}` : "Resolution time unavailable"}</small>
          </section>}
          {actionError && <p className="error" role="alert">{actionError}</p>}
          {selected.sourceState === "Deferred" && selected.group && <div className="dialog-actions">
            <button disabled={actionBusy} className="primary" onClick={() => void performAction(() => reopen(selected))}>{actionBusy ? "Reopening…" : "Return to Needs action"}</button>
          </div>}
          {selected.sourceState === "Resolved" && selected.group && <div className="dialog-actions">
            <button disabled={actionBusy} className="primary" onClick={() => void performAction(() => reopen(selected))}>{actionBusy ? "Reopening…" : "Reopen decision"}</button>
          </div>}
          {openView && selected.group && (
            <div className="dialog-actions">
              <button disabled={actionBusy} onClick={() => void performAction(() => defer(selected))}>Defer</button>
              {selected.group?.category === "unknown" && <button disabled={actionBusy} onClick={() => void performAction(() => applyBulkAction(selected, "ClassifySupportContent"))}>Classify as support content</button>}
              {selected.group?.category === "unknown" && selected.group.pathPattern.endsWith("/*") && <button disabled={actionBusy} onClick={() => void performAction(() => applyBulkAction(selected, "ExcludeFolderPattern"))}>{`Exclude ${selected.group.pathPattern}`}</button>}
              {selected.group?.category === "unknown" && selected.group.platform && <button disabled={actionBusy} onClick={() => void performAction(() => applyBulkAction(selected, "AcceptPlatform"))}>{`Accept ${platformName(selected.group.platform)} platform`}</button>}
              {selected.group.category !== "unknown" && <button disabled={actionBusy} onClick={() => confirmResolve(selected)}>Resolve group</button>}
              {selected.group.category !== "unknown" && <a className="button primary" href={href("Activity", "scans")} onClick={() => setSelected(null)}>Verify with a scan</a>}
            </div>
          )}
          {selected.finding && <div className="dialog-actions attention-finding-actions">
            {selected.finding.artifactId && <a className="button primary" href={href("Library", "files", selected.finding.artifactId)} onClick={() => setSelected(null)}>Open affected file</a>}
            <a className="button secondary" href={href("Activity", "scans")} onClick={() => setSelected(null)}>Verify with a scan</a>
          </div>}
          {selected.kind === "summary" && <div className="dialog-actions attention-finding-actions">
            <a className="button primary" href={selected.category === "unknown" ? href("Library", "files") : href("Activity", "snapshots")} onClick={() => setSelected(null)}>{selected.category === "unknown" ? "Inspect source files" : "Inspect storage evidence"}</a>
          </div>}
          <details>
            <summary>Show evidence details</summary>
            <pre>
              {selected.group
                ? JSON.stringify(selected.group, null, 2)
                : selected.review
                ? JSON.stringify(
                    JSON.parse(selected.review.payloadJson),
                    null,
                    2,
                  )
                : JSON.stringify(selected.finding, null, 2)}
            </pre>
          </details>
        </Overlay>
      )}
    </>
  );
}
const stateForCategory = (category: string): ReviewStateName =>
  category === "resolved" ? "Resolved" : category === "deferred" ? "Deferred" : "Open";
const categorize = (text: string) => {
  const t = text.toLowerCase();
  if (
    t.includes("missing") ||
    t.includes("incomplete") ||
    t.includes("companion")
  )
    return "incomplete";
  if (t.includes("unknown") || t.includes("unclassified")) return "unknown";
  if (t.includes("duplicate")) return "duplicates";
  if (t.includes("changed") || t.includes("integrity") || t.includes("damaged"))
    return "changed";
  return "decisions";
};
const categoryLabel = (id: string) =>
  categories.find((x) => x[0] === id)?.[1] || "Needs attention";
const plainReason = (r: string) =>
  r
    .replace(/artifact/gi, "file")
    .replace(/bundle/gi, "related file group")
    .replace(/classification/gi, "identification");
const plainFinding = (f: Finding) =>
  `${f.category.replace(/artifact/gi, "File")}: ${f.message.split(".").shift()}`;
const severityLabel = (s: string) =>
  ({ Critical: "Critical", Error: "Critical", Warning: "Warning", Notice: "Notice", Info: "Info" } as Record<string, string>)[s] ?? s;
const tone = (s: string) =>
  s.toLowerCase().includes("critical") || s.toLowerCase().includes("error")
    ? "danger"
    : s.toLowerCase().includes("warn")
      ? "warn"
      : "info";
