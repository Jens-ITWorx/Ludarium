import { api } from "./client";
import type { GameGroup, RemotePlayers } from "./types";

/**
 * Session-wide reads that every game detail used to repeat.
 *
 * Opening a game asked for the full collection list and the remote-player configuration each time,
 * and again whenever the detail re-rendered its data. Neither changes while a detail is open, so
 * one in-flight or recent response is shared. A collection change dispatches
 * `ludarium:collections`, which drops the cached list; the player configuration expires after a
 * minute so a change made in Settings is picked up without a reload. A failed request is never
 * cached. Callers keep their own AbortSignal checks: the shared request is not cancelled when one
 * caller goes away, because another may still be waiting for it.
 */
type Entry = { promise: Promise<unknown>; expires: number };
const cache = new Map<string, Entry>();

function shared<T>(path: string, ttl: number): Promise<T> {
  const now = Date.now();
  const hit = cache.get(path);
  if (hit && hit.expires > now) return hit.promise as Promise<T>;
  const promise = api<T>(path);
  const entry = { promise, expires: now + ttl };
  cache.set(path, entry);
  promise.catch(() => {
    if (cache.get(path) === entry) cache.delete(path);
  });
  return promise;
}

export const sharedCollections = () => shared<GameGroup[]>("/collections", 5 * 60_000);
export const sharedRemotePlayers = () => shared<RemotePlayers>("/system/remote-players", 60_000);

export function clearSharedRequests(path?: string) {
  if (path) cache.delete(path);
  else cache.clear();
}

if (typeof window !== "undefined") {
  addEventListener("ludarium:collections", () => clearSharedRequests("/collections"));
  addEventListener("ludarium:unauthorized", () => clearSharedRequests());
}
