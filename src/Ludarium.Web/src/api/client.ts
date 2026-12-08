import { formatNumber } from "../i18n/format";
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
/**
 * A failed API request. The message is the server's own explanation when it gave one; the HTTP
 * status lets callers tell a conflict or a missing record from other failures.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly body: unknown;

  constructor(message: string, status: number, body?: unknown) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.body = body;
  }
}

/**
 * The human-readable reason in an error body. Endpoints answer with RFC 7807 problem details
 * (`detail`, `title`) or a plain `{ message }`; the most specific text wins.
 */
export function errorMessage(body: unknown, fallback: string): string {
  if (body && typeof body === "object") {
    const record = body as Record<string, unknown>;
    for (const key of ["detail", "message", "title"]) {
      const value = record[key];
      if (typeof value === "string" && value.trim()) return value;
    }
  }
  return fallback || "The request failed.";
}



/**
 * Raw HTTP reason phrases ("Not Found", "Internal Server Error") were shown to operators verbatim.
 * A server's own problem detail is kept, because it says what actually went wrong; a bare reason
 * phrase is replaced with what it means for the person reading it.
 */
const reasonPhrase = /^(?:bad request|unauthorized|forbidden|not found|method not allowed|conflict|gone|payload too large|content too large|unsupported media type|too many requests|internal server error|not implemented|bad gateway|service unavailable|gateway timeout|error|failed)$/i;
export function friendlyHttpMessage(status: number, message?: string | null) {
  const text = (message ?? "").trim();
  if (text && !reasonPhrase.test(text) && !/^HTTP \d{3}$/.test(text)) return text;
  if (status === 400) return "The server could not accept this request. Reload the page and try again.";
  if (status === 403) return "This action is not allowed for the current administrator token.";
  if (status === 404) return "The requested record could not be found. It may have been removed by a recent scan.";
  if (status === 409) return "This record changed while you were working. Reload it and try again.";
  if (status === 413) return "The file is larger than the server accepts.";
  if (status === 429) return "The server is busy. Wait a moment, then try again.";
  if (status === 502 || status === 503 || status === 504) return "Ludarium’s server is not responding right now. Check that it is running, then try again.";
  if (status >= 500) return "The server could not complete the request. Your archive is unaffected; try again in a moment.";
  return "The request could not be completed. Try again in a moment.";
}
const unreachable = "Ludarium’s server could not be reached. Check the connection, then try again.";
async function send(path: string, init: RequestInit) {
  try {
    return await fetch("/api/v1" + path, init);
  } catch (error) {
    // A cancelled request is the caller's own decision and must stay recognisable as one.
    if (error instanceof DOMException && error.name === "AbortError") throw error;
    if ((error as { name?: string })?.name === "AbortError") throw error;
    throw new Error(unreachable);
  }
}
async function failure(response: Response): Promise<ApiError> {
  const body: unknown = await response.json().catch(() => undefined);
  return new ApiError(friendlyHttpMessage(response.status, errorMessage(body, response.statusText)), response.status, body);
}
export async function api<T = unknown>(
  path: string,
  init?: RequestInit,
): Promise<T> {
  const token = readToken();
  const response = await send(path, {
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
  if (!response.ok) throw await failure(response);
  if (response.status === 202 || response.status === 204) return undefined as T;
  return response.json();
}
/** Whether this server has an administrator password, so the sign-in screen knows what to ask for. */
export async function signInMethods(signal?: AbortSignal): Promise<{ password: boolean }> {
  try {
    const response = await send("/auth/methods", { signal });
    return response.ok ? await response.json() : { password: false };
  } catch {
    return { password: false };
  }
}
/**
 * Signs in with the administrator password. The server answers with a session key that is kept and
 * sent exactly like the token; the password itself is never stored.
 */
export async function signInWithPassword(password: string, remember: boolean) {
  const response = await send("/auth/login", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ password, remember }),
  });
  if (!response.ok) throw await failure(response);
  const session: { token: string; expiresAt: string } = await response.json();
  storeToken(session.token, remember);
}
/** Ends this session on the server, then forgets it here. Forgetting never waits on the network. */
export function signOut() {
  const token = readToken();
  clearToken();
  if (token) void send("/auth/logout", { method: "POST", headers: { Authorization: "Bearer " + token } }).catch(() => undefined);
}
export async function apiBlob(path: string, signal?: AbortSignal) {
  const token = readToken();
  const response = await send(path, {
    signal,
    headers: token ? { Authorization: `Bearer ${token}` } : {},
  });
  if (response.status === 401) {
    clearToken();
    dispatchEvent(new Event("ludarium:unauthorized"));
  }
  if (!response.ok || response.status === 204) {
    if (response.status === 404 || response.status === 204) return null;
    throw new ApiError(friendlyHttpMessage(response.status, response.statusText), response.status);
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
  if (!response.ok) throw await failure(response);
  return response.json();
}
/** A storage size in the interface language's decimal notation ("349.8 GB" / "349,8 GB"). */
export const bytes = (n: number) => {
  const scaled = (value: number, digits: number) => formatNumber(value, { minimumFractionDigits: digits, maximumFractionDigits: digits });
  return n >= 1e12
    ? `${scaled(n / 1e12, 2)} TB`
    : n >= 1e9
      ? `${scaled(n / 1e9, 1)} GB`
      : n >= 1e6
        ? `${scaled(n / 1e6, 1)} MB`
        : n >= 1e3
          ? `${scaled(n / 1e3, 1)} KB`
          : `${formatNumber(n)} B`;
};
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
  genesis: "Sega Genesis",
  mastersystem: "Sega Master System",
  gamegear: "Sega Game Gear",
  nds: "Nintendo DS",
  "3ds": "Nintendo 3DS",
  gamecube: "Nintendo GameCube",
  wii: "Nintendo Wii",
  wiiu: "Nintendo Wii U",
  "wii-u": "Nintendo Wii U",
  switch: "Nintendo Switch",
  switch2: "Nintendo Switch 2",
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
