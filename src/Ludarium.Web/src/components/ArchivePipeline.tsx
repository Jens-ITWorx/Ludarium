type PipelineState = "idle" | "running" | "paused" | "warning" | "complete";

const stages = [
  ["source", "Read-only source", "Observed in place"],
  ["discover", "Discover", "Bounded inventory"],
  ["identify", "Identify", "Headers + hashes"],
  ["evidence", "Evidence", "Provenance retained"],
  ["ready", "Play or review", "Never guessed"],
] as const;

export function ArchivePipeline({
  state = "idle",
  activeStage = 0,
  compact = false,
  label = "How Ludarium turns a read-only source into a trustworthy catalog",
}: {
  state?: PipelineState;
  activeStage?: number;
  compact?: boolean;
  label?: string;
}) {
  const reached = state === "complete" ? stages.length - 1 : Math.max(0, Math.min(stages.length - 1, activeStage));
  return (
    <div className={`archive-pipeline ${state} ${compact ? "compact" : ""}`} role="img" aria-label={label}>
      <span className="pipeline-track" aria-hidden="true"><i style={{ width: `${reached / (stages.length - 1) * 100}%` }} /></span>
      {stages.map(([id, title, detail], index) => (
        <span className={`pipeline-stage ${index < reached ? "passed" : index === reached ? "current" : ""} ${index === 0 || index === stages.length - 1 ? "edge" : ""}`} key={id}>
          <i aria-hidden="true"><b>{index === 0 ? "RO" : index + 1}</b></i>
          <span><strong>{title}</strong>{!compact && <small>{detail}</small>}</span>
        </span>
      ))}
      <span className="pipeline-state" aria-hidden="true">{state === "running" ? "Live" : state === "paused" ? "Paused" : state === "warning" ? "Review" : state === "complete" ? "Ready" : "Protected"}</span>
    </div>
  );
}
