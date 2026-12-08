export const tokenKey = "ludarium.adminToken";

/**
 * Where the administrator token is kept.
 *
 * The default is this tab only, so closing it signs out. An operator can deliberately choose to stay
 * signed in on a device they trust; that choice is theirs to make and to reverse, and it is the only
 * thing that ever writes the token to durable storage.
 */
export function readToken() {
  return sessionStorage.getItem(tokenKey) ?? localStorage.getItem(tokenKey);
}

export function storeToken(token: string, remember: boolean) {
  clearToken();
  (remember ? localStorage : sessionStorage).setItem(tokenKey, token);
}

export function clearToken() {
  sessionStorage.removeItem(tokenKey);
  localStorage.removeItem(tokenKey);
}
export async function api<T = unknown>(
  path: string,
  init?: RequestInit,
): Promise<T> {
  const token = readToken();
  const response = await fetch("/api/v1" + path, {
    ...init,
    headers: {
      "Content-Type": "application/json",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...init?.headers,
    },
  });
  if (response.status === 401) {
    clearToken();
    dispatchEvent(new Event("ludarium:unauthorized"));
  }
  if (!response.ok) {
    const body = await response
      .json()
      .catch(() => ({ title: response.statusText }));
    throw new Error(body.detail || body.title || response.statusText);
  }
  if (response.status === 202 || response.status === 204) return undefined as T;
  return response.json();
}
export async function apiBlob(path: string, signal?: AbortSignal) {
  const token = readToken();
  const response = await fetch("/api/v1" + path, {
    signal,
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  });
  if (response.status === 401) {
    clearToken();
    dispatchEvent(new Event("ludarium:unauthorized"));
  }
  if (!response.ok || response.status === 204) {
    if (response.status === 404 || response.status === 204) return null;
    throw new Error(response.statusText || "The request failed.");
  }
  return response.blob();
}
export async function apiDownload(path: string, filename: string) {
  const blob = await apiBlob(path);
  if (!blob) throw new Error("The export was empty.");
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = filename;
  anchor.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}
export async function apiUpload<T>(path: string, file: File, headers: HeadersInit = {}): Promise<T> {
  const token = readToken();
  const response = await fetch("/api/v1" + path, {
    method: "PUT",
    body: file,
    headers: {
      "Content-Type": file.type || "application/octet-stream",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...headers,
    },
  });
  if (response.status === 401) {
    clearToken();
    dispatchEvent(new Event("ludarium:unauthorized"));
  }
  if (!response.ok) {
    const body = await response.json().catch(() => ({ title: response.statusText }));
    throw new Error(body.detail || body.title || response.statusText);
  }
  return response.json();
}
export const bytes = (n: number) =>
  n >= 1e12
    ? `${(n / 1e12).toFixed(2)} TB`
    : n >= 1e9
      ? `${(n / 1e9).toFixed(1)} GB`
      : n >= 1e6
        ? `${(n / 1e6).toFixed(1)} MB`
        : n >= 1e3
          ? `${(n / 1e3).toFixed(1)} KB`
          : `${n} B`;
export const platformNames: Record<string, string> = {
  windows: "Windows PC",
  psx: "PlayStation",
  ps2: "PlayStation 2",
  ps3: "PlayStation 3",
  ps4: "PlayStation 4",
  ps5: "PlayStation 5",
  psp: "PlayStation Portable",
  psvita: "PlayStation Vita",
  nes: "Nintendo Entertainment System",
  snes: "Super Nintendo",
  n64: "Nintendo 64",
  gb: "Game Boy",
  gbc: "Game Boy Color",
  gba: "Game Boy Advance",
  nds: "Nintendo DS",
  "3ds": "Nintendo 3DS",
  gamecube: "Nintendo GameCube",
  wii: "Nintendo Wii",
  wiiu: "Nintendo Wii U",
  "wii-u": "Nintendo Wii U",
  switch: "Nintendo Switch",
  xbox: "Xbox",
  xbox360: "Xbox 360",
  "xbox-360": "Xbox 360",
  xboxone: "Xbox One",
  "xbox-one": "Xbox One",
  xboxseries: "Xbox Series X|S",
  "xbox-series": "Xbox Series X|S",
};
export const platformName = (id: string | null) =>
  id ? platformNames[id] || id.toUpperCase() : "Unknown";
