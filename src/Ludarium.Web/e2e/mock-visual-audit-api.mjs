import { createServer } from "node:http";

const port = Number(process.env.LUDARIUM_VISUAL_AUDIT_PORT ?? 8734);
const now = "2026-08-23T18:00:00Z";
const ids = Array.from({ length: 8 }, (_, index) => `00000000-0000-0000-0000-0000000000${String(index + 1).padStart(2, "0")}`);
const titles = ["Gravity Circuit", "Sea of Stars", "Lumines", "Odin Sphere", "Tearaway", "Wipeout 2048", "Shovel Knight", "Child of Light"];
const games = ids.map((id, index) => ({ id, title: titles[index], createdAt: now, version: 1, origin: "Scan" }));
const releases = games.map((game, index) => ({ id: `10000000-0000-0000-0000-0000000000${String(index + 1).padStart(2, "0")}`, gameId: game.id, title: game.title, platform: "psvita", region: "Europe", revision: null, version: 1, origin: "Scan" }));
const wishlistItems = games.slice(0, 3).map((game, index) => ({
  id: `40000000-0000-0000-0000-0000000000${String(index + 1).padStart(2, "0")}`, gameId: game.id,
  title: game.title, platform: "psvita", priority: index === 0 ? "High" : "Normal",
  notes: index === 0 ? "Collector's edition" : null, status: index === 2 ? "WaitingForSale" : "Interested",
  desiredPrice: index === 2 ? 25 : null, currentPrice: index === 2 ? 20 : null, currency: "EUR",
  storeName: null, storeUrl: null, edition: null, region: "Europe", releaseDate: null,
  externalProvider: null, externalId: null, artworkUrl: null, createdAt: now, updatedAt: now, version: 1,
}));
const platforms = [
  { platform: "psvita", games: 8, artifacts: 12, bytes: 26_400_000_000 },
  { platform: "gamecube", games: 6, artifacts: 9, bytes: 8_400_000_000 },
  { platform: "xbox-series", games: 4, artifacts: 5, bytes: 315_000_000_000 },
];
const status = {
  version: "visual-audit", schemaVersion: 27, libraries: 3, artifacts: 26, presentArtifacts: 26,
  games: 18, releases: 18, bundles: 3, totalBytes: 349_800_000_000, hashedArtifacts: 24,
  recognizedArtifacts: 25, unknownArtifacts: 1, missingArtifacts: 1, duplicateArtifacts: 0,
  duplicateBytes: 0, openReviews: 2, criticalFindings: 0, activeScans: 0,
  rootsRequiringAttention: 0, excludedSupportGames: 0, unresolvedGameCandidates: 1,
  lastFullScanAt: "2026-08-22T18:00:00Z", lastIncrementalScanAt: "2026-08-23T17:30:00Z",
  catalogImportedWithoutScan: false, confidencePercent: 96.4,
};

const review = (state) => ({
  id: `20000000-0000-0000-0000-0000000000${state === "Deferred" ? "02" : state === "Resolved" ? "03" : "01"}`,
  reason: state === "Resolved" ? "Unknown platform classification" : "Incomplete related file group",
  severity: state === "Open" ? "Warning" : "Notice", state, payloadJson: "{}", createdAt: now,
  resolvedAt: state === "Resolved" ? now : null,
  resolution: state === "Resolved" ? "Accepted PlayStation Vita after header verification" : null,
});
const group = (state) => {
  const item = review(state);
  return {
    key: `${state.toLowerCase()}-visual-group`, category: state === "Resolved" ? "unknown" : "incomplete",
    reason: item.reason, severity: item.severity, count: state === "Open" ? 2 : 1,
    estimatedBytes: 940_000_000, library: "Handhelds", platform: "psvita",
    pathPattern: "PS Vita/Review/*", oldestAt: now, newestAt: now,
    recommendedAction: state === "Resolved" ? "Inspect the recorded decision" : "Verify the companion files with a scan",
    reviewIds: state === "Open" ? [item.id, "20000000-0000-0000-0000-000000000004"] : [item.id],
    resolution: item.resolution, resolvedAt: item.resolvedAt, totalCount: state === "Open" ? 2 : 1,
  };
};

function json(response, body, statusCode = 200) {
  response.writeHead(statusCode, { "content-type": "application/json; charset=utf-8", "cache-control": "no-store" });
  response.end(JSON.stringify(body));
}

function coverSvg(index) {
  const hues = [214, 167, 284, 24, 346, 198, 48, 252];
  const hue = hues[index % hues.length];
  return `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 750 960"><defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop stop-color="hsl(${hue} 78% 58%)"/><stop offset="1" stop-color="hsl(${(hue + 54) % 360} 62% 17%)"/></linearGradient></defs><rect width="750" height="960" rx="28" fill="url(#g)"/><path d="M80 710 275 380l118 170 96-135 181 295z" fill="#fff" opacity=".18"/><circle cx="565" cy="235" r="112" fill="#fff" opacity=".14"/><rect x="78" y="782" width="594" height="18" rx="9" fill="#fff" opacity=".72"/><rect x="78" y="825" width="402" height="12" rx="6" fill="#fff" opacity=".35"/></svg>`;
}

export const server = createServer((request, response) => {
  const url = new URL(request.url ?? "/", `http://127.0.0.1:${port}`);
  const path = url.pathname.replace(/^\/api\/v1/, "");
  if (request.method === "OPTIONS") return json(response, {});
  if (path === "/system/status") return json(response, status);
  if (path === "/system/health") return json(response, { critical: 0, warning: 1, notice: 1, unknown: 1, missing: 1, incompleteBundles: 1, recentFindings: [] });
  if (path === "/platforms") return json(response, platforms);
  if (path === "/system/settings") return json(response, {
    reviewRetentionDays: 365, auditRetentionDays: 365, exportRetentionDays: 30, defaultPageSize: 48,
    defaultScanMode: "Quick", version: 1, updatedAt: now,
  });
  if (path === "/wishlist/summary") return json(response, { total: wishlistItems.length, highPriority: 1, upcoming: 0, priceDrops: 1 });
  if (path === "/wishlist") return json(response, { items: wishlistItems, pageNumber: 1, pageSize: 24, total: wishlistItems.length });
  if (/^\/wishlist\/[^/]+\/artwork$/.test(path)) return json(response, null, 404);
  if (path === "/collections" || path === "/tags" || path === "/system/remote-players") return json(response, path === "/system/remote-players" ? {} : []);
  if (path === "/games" || path === "/artifacts") {
    const query = url.searchParams.get("q")?.toLowerCase() ?? "";
    const platform = url.searchParams.get("platform");
    const filtered = path === "/artifacts" || url.searchParams.get("favorite") === "true" || url.searchParams.get("playable") === "true"
      ? []
      : games.filter((game) => game.title.toLowerCase().includes(query) && (!platform || releases.some((release) => release.gameId === game.id && release.platform === platform)));
    const page = Number(url.searchParams.get("page") ?? 1);
    const pageSize = Number(url.searchParams.get("pageSize") ?? 48);
    return json(response, { items: filtered.slice((page - 1) * pageSize, page * pageSize), page, pageSize, total: filtered.length });
  }
  if (path === "/releases") {
    const gameId = url.searchParams.get("gameId");
    return json(response, gameId ? releases.filter((release) => release.gameId === gameId) : releases);
  }
  if (path === "/games/recently-played" || /^\/games\/(?:[a-z0-9]+-)?play-capabilities$/.test(path)) return json(response, []);
  const gameDetail = path.match(/^\/games\/([^/]+)$/);
  if (request.method === "GET" && gameDetail) {
    const game = games.find((item) => item.id === gameDetail[1]);
    return game ? json(response, game) : json(response, { message: "Game not found" }, 404);
  }
  const detailResource = path.match(/^\/games\/([^/]+)\/(claims|artwork-info|artwork-candidates|tags|state|relations|media|achievements|data|play-capability)$/);
  if (request.method === "GET" && detailResource) {
    const [,, resource] = detailResource;
    if (resource === "artwork-info") return json(response, { source: "Libretro", contentType: "image/svg+xml", length: null });
    if (resource === "state") return json(response, {
      gameId: detailResource[1], favorite: false, status: "Backlog", rating: null, difficulty: null,
      completionPercent: null, notes: null, playCount: 0, lastPlayedAt: null, updatedAt: now, version: 1,
    });
    if (resource === "play-capability") return json(response, {
      gameId: detailResource[1], available: false, state: "UnsupportedPlatform",
      message: "No present ROM is linked to this game.", platform: "psvita",
      emulator: null, core: null, desktopRecommended: true, checkedAt: now, automaticRestore: false,
    });
    if (resource === "achievements") return json(response, null);
    return json(response, []);
  }
  const artwork = path.match(/^\/games\/([^/]+)\/artwork$/);
  if (artwork) {
    const index = Math.max(0, ids.indexOf(artwork[1]));
    response.writeHead(200, { "content-type": "image/svg+xml", "cache-control": "no-store" });
    return response.end(coverSvg(index));
  }
  if (path === "/review-items") {
    const state = url.searchParams.get("state") ?? "Open";
    const item = review(state);
    return json(response, { items: [item], page: 1, pageSize: 200, total: 1 });
  }
  if (path === "/review-groups") return json(response, [group(url.searchParams.get("state") ?? "Open")]);
  if (request.method === "POST" && path === "/review-groups/preview") {
    const selected = group("Open");
    return json(response, {
      reviews: selected.reviewIds.length, artifacts: 1, bytes: selected.estimatedBytes,
      libraries: [selected.library], platforms: [selected.platform],
      samplePaths: ["PS Vita/Review/companion.bin"], alreadyResolved: 0,
    });
  }
  // The paged, filtered group search Attention reads since 0.4: one page holding the single group.
  if (path === "/review-group-items") {
    const items = [group(url.searchParams.get("state") ?? "Open")];
    return json(response, { items, page: Number(url.searchParams.get("page") ?? 1), pageSize: Number(url.searchParams.get("pageSize") ?? 50), total: items.length });
  }
  if (request.method === "POST" && ["/review-groups/resolve", "/review-groups/defer", "/review-groups/reopen", "/review-groups/apply"].includes(path)) return json(response, { id: "30000000-0000-0000-0000-000000000001" });
  if (request.method === "POST" && (/^\/review-items\/.+\/(?:defer|reopen)$/.test(path) || /^\/review-operations\/.+\/undo$/.test(path))) return json(response, {});
  return json(response, []);
}).listen(port, "127.0.0.1", () => console.log(`Visual audit API listening on http://127.0.0.1:${server.address().port}`));
