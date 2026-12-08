import { useMemo, useState } from "react";
import type { CSSProperties } from "react";
import { bytes, platformName } from "../../api/client";
import type { PlatformSummary, StorageData } from "../../api/types";
import { href } from "../../app/routes";
import { PlatformVisual } from "../../components/PlatformVisual";

type AtlasEntry = PlatformSummary & {
  id: string;
  label: string;
  aggregate: boolean;
  weight: number;
};

type AtlasTile = AtlasEntry & {
  left: number;
  top: number;
  width: number;
  height: number;
};

const atlasAccents = [
  "var(--accent)",
  "var(--good)",
  "var(--accent-2)",
  "var(--brand)",
  "var(--warn)",
  "var(--accent)",
  "var(--good)",
];

function splitEntries(entries: AtlasEntry[], left: number, top: number, width: number, height: number): AtlasTile[] {
  if (entries.length === 1) return [{ ...entries[0], left, top, width, height }];
  const total = entries.reduce((sum, entry) => sum + entry.weight, 0);
  let splitAt = 1;
  let firstWeight = entries[0].weight;
  while (splitAt < entries.length - 1 && firstWeight + entries[splitAt].weight <= total / 2) {
    firstWeight += entries[splitAt].weight;
    splitAt += 1;
  }
  const ratio = Math.max(0.24, Math.min(0.76, firstWeight / total));
  const first = entries.slice(0, splitAt);
  const second = entries.slice(splitAt);
  if (width >= height) {
    const firstWidth = width * ratio;
    return [
      ...splitEntries(first, left, top, firstWidth, height),
      ...splitEntries(second, left + firstWidth, top, width - firstWidth, height),
    ];
  }
  const firstHeight = height * ratio;
  return [
    ...splitEntries(first, left, top, width, firstHeight),
    ...splitEntries(second, left, top + firstHeight, width, height - firstHeight),
  ];
}

export function buildArchiveAtlas(platforms: PlatformSummary[]): AtlasTile[] {
  if (!platforms.length) return [];
  const ranked = [...platforms].sort((a, b) => b.bytes - a.bytes || b.games - a.games || a.platform.localeCompare(b.platform));
  const primary = ranked.slice(0, 6);
  const remainder = ranked.slice(6);
  const entries: AtlasEntry[] = primary.map((platform) => ({
    ...platform,
    id: platform.platform,
    label: platformName(platform.platform),
    aggregate: false,
    weight: Math.max(1, platform.bytes || platform.games),
  }));
  if (remainder.length) {
    const aggregate = remainder.reduce(
      (total, platform) => ({
        artifacts: total.artifacts + platform.artifacts,
        bytes: total.bytes + platform.bytes,
        games: total.games + platform.games,
      }),
      { artifacts: 0, bytes: 0, games: 0 },
    );
    entries.push({
      ...aggregate,
      id: "other-platforms",
      platform: "other-platforms",
      label: `${remainder.length} more platforms`,
      aggregate: true,
      weight: Math.max(1, aggregate.bytes || aggregate.games),
    });
  }
  return splitEntries(entries, 0, 0, 100, 100);
}

export function ArchiveAtlas({ platforms, storage }: { platforms: PlatformSummary[]; storage: StorageData | null }) {
  const tiles = useMemo(() => buildArchiveAtlas(platforms), [platforms]);
  const [selectedId, setSelectedId] = useState(tiles[0]?.id ?? "");
  const activeId = tiles.some((tile) => tile.id === selectedId) ? selectedId : tiles[0]?.id;
  const selected = tiles.find((tile) => tile.id === activeId) ?? tiles[0];
  const totalBytes = platforms.reduce((sum, platform) => sum + platform.bytes, 0);
  const totalGames = platforms.reduce((sum, platform) => sum + platform.games, 0);
  const selectedShare = selected
    ? Math.round(((totalBytes ? selected.bytes / totalBytes : selected.games / Math.max(1, totalGames)) * 100) * 10) / 10
    : 0;

  if (!tiles.length) {
    return <div className="collection-map-empty" aria-label="Collection map waiting for the first scan"><span><i /><i /><i /></span><p><b>Your collection map will grow here</b><small>Platforms, storage and verified playable copies appear after the first scan.</small></p></div>;
  }

  return (
    <div className="archive-atlas" aria-label="Interactive archive atlas">
      <div className="archive-atlas-map">
        <div className="archive-atlas-map-heading" aria-hidden="true"><span>ARCHIVE TOPOLOGY</span><small>WEIGHTED BY STORED DATA</small></div>
        <ol aria-label="Platforms sized by stored data">
          {tiles.map((tile, index) => {
            const url = tile.aggregate
              ? href("Library", "platforms")
              : `${href("Library", "games")}&platform=${encodeURIComponent(tile.platform)}`;
            const share = totalBytes ? (tile.bytes / totalBytes) * 100 : (tile.games / Math.max(1, totalGames)) * 100;
            const style = {
              left: `${tile.left}%`,
              top: `${tile.top}%`,
              width: `${tile.width}%`,
              height: `${tile.height}%`,
              "--atlas-accent": atlasAccents[index % atlasAccents.length],
              "--atlas-share": `${Math.max(4, share)}%`,
            } as CSSProperties;
            return (
              <li key={tile.id} style={style} className={selected?.id === tile.id ? "selected" : ""}>
                <a
                  href={url}
                  aria-label={`${tile.label}, ${tile.games.toLocaleString()} games, ${bytes(tile.bytes)}`}
                  onFocus={() => setSelectedId(tile.id)}
                  onPointerEnter={() => setSelectedId(tile.id)}
                >
                  <span className="archive-atlas-index">{String(index + 1).padStart(2, "0")}</span>
                  <span className="archive-atlas-tile-copy">
                    <b>{tile.label}</b>
                    <small>{tile.games.toLocaleString()} games</small>
                    <em>{bytes(tile.bytes)}</em>
                  </span>
                  <i aria-hidden="true"><span /></i>
                </a>
              </li>
            );
          })}
        </ol>
      </div>
      {selected && (
        <aside className="archive-atlas-ledger" aria-live="polite">
          <span className="eyebrow">ARCHIVE LEDGER</span>
          <div className="archive-atlas-platform-mark" aria-hidden="true">
            {selected.aggregate ? <span>＋</span> : <PlatformVisual platform={selected.platform} compact />}
          </div>
          <div>
            <h3>{selected.label}</h3>
            <p>{selected.aggregate ? "Smaller collections kept visible as one region." : "A measured region in your read-only archive."}</p>
          </div>
          <dl>
            <div><dt>Archive share</dt><dd>{selectedShare.toLocaleString()}%</dd></div>
            <div><dt>Games</dt><dd>{selected.games.toLocaleString()}</dd></div>
            <div><dt>Stored data</dt><dd>{bytes(selected.bytes)}</dd></div>
            <div><dt>Indexed files</dt><dd>{selected.artifacts.toLocaleString()}</dd></div>
          </dl>
          <a className="button secondary compact" href={selected.aggregate ? href("Library", "platforms") : `${href("Library", "games")}&platform=${encodeURIComponent(selected.platform)}`}>
            {selected.aggregate ? "Open platform overview" : "Open this shelf"}<span aria-hidden="true">→</span>
          </a>
          {storage?.libraries?.length ? (
            <div className="archive-atlas-sources">
              <span>READ-ONLY SOURCES</span>
              {storage.libraries.map((library) => <small key={library.name}><b data-l10n="off">{library.name}</b>{bytes(library.bytes)}</small>)}
            </div>
          ) : null}
        </aside>
      )}
    </div>
  );
}
