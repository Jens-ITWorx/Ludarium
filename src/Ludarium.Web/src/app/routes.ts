export type PrimaryRoute =
  | "Home"
  | "Library"
  | "Wishlist"
  | "Attention"
  | "Activity"
  | "Settings";
export type Route = {
  page: PrimaryRoute;
  section: string;
  id?: string;
  filter?: string;
  playable?: boolean;
};
const redirects: Record<string, Route> = {
  Overview: { page: "Home", section: "overview" },
  Games: { page: "Library", section: "games" },
  Platforms: { page: "Library", section: "platforms" },
  "Windows Archive": { page: "Library", section: "windows" },
  Bundles: { page: "Attention", section: "incomplete" },
  Storage: { page: "Library", section: "platforms" },
  "Review Center": { page: "Attention", section: "decisions" },
  "Library Health": { page: "Attention", section: "decisions" },
  "Scans & Jobs": { page: "Activity", section: "scans" },
  "Snapshots & Exports": { page: "Activity", section: "snapshots" },
  "Catalog Sources": { page: "Settings", section: "catalogs" },
};
export function parseRoute(): Route {
  const raw = decodeURIComponent(location.hash.slice(1)) || "Home";
  if (redirects[raw]) return redirects[raw];
  const [pagePart, query = ""] = raw.split("?");
  const page = (
    ["Home", "Library", "Wishlist", "Attention", "Activity", "Settings"].includes(pagePart)
      ? pagePart
      : "Home"
  ) as PrimaryRoute;
  const params = new URLSearchParams(query);
  return {
    page,
    section:
      params.get("view") ||
      {
        Home: "overview",
        Library: "games",
        Wishlist: "all",
        Attention: "decisions",
        Activity: "scans",
        Settings: "libraries",
      }[page],
    id: params.get("id") || undefined,
    filter: params.get("platform") || undefined,
    playable: params.get("playable") === "true",
  };
}
export function href(page: PrimaryRoute, section?: string, id?: string) {
  const params = new URLSearchParams();
  if (section) params.set("view", section);
  if (id) params.set("id", id);
  return `#${page}${params.size ? `?${params}` : ""}`;
}

export function gameDetailsHref(id: string, platform?: string, playable = false) {
  const params = new URLSearchParams({ view: "games", id });
  if (platform && platform !== "all") params.set("platform", platform);
  if (playable) params.set("playable", "true");
  return `#Library?${params}`;
}

export function openGameDetails(id: string, platform?: string, playable = false) {
  openDetails(gameDetailsHref(id, platform, playable), "game");
}

export function openFileDetails(id: string, windows: boolean) {
  openDetails(href("Library", windows ? "windows" : "files", id), "file");
}

function openDetails(target: string, kind: "game" | "file") {
  if (location.hash === target) return;
  history.pushState(
    { ...history.state, ludariumOverlay: kind, ludariumOverlayFrom: location.hash || href("Home") },
    "",
    target,
  );
  dispatchEvent(new PopStateEvent("popstate", { state: history.state }));
}
