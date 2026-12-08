import type {
  NativeRemotePlayCapability, NativeRemotePlayerSession, NativeSaveData, NativeSaveDataResult,
  RemotePlayers,
} from "./types";
import { api } from "./client";

/**
 * Which isolated player owns which platform.
 *
 * The server is the authority — this mirrors `NativeRemotePlayerRegistry` — but the interface has to
 * know before it has asked anything, so it can decide which capability endpoint to call. Keeping the
 * mapping here is what removes the `["gamecube", "wii"]` literal that used to be repeated across the
 * library workspace, the game detail panel and the playability workspace.
 */
export const nativePlayers = [
  { key: "switch", emulator: "Eden", platforms: ["switch"] },
  { key: "switch2", emulator: "Eglantine", platforms: ["switch2"] },
  { key: "dolphin", emulator: "Dolphin", platforms: ["gamecube", "wii"] },
] as const;

export type NativePlayerKey = (typeof nativePlayers)[number]["key"];

const byPlatform = new Map<string, (typeof nativePlayers)[number]>(
  nativePlayers.flatMap((player) => player.platforms.map((platform) => [platform, player] as const)),
);

export const nativePlatforms = [...byPlatform.keys()];

export function nativePlayerFor(platform: string | null | undefined) {
  return platform ? byPlatform.get(platform.toLowerCase()) : undefined;
}

/**
 * Resolve the single native player a game belongs to. A game whose releases name two native
 * platforms is deliberately unresolvable: Ludarium must never guess which disc to launch.
 */
export function nativePlayerForReleases(platforms: (string | null | undefined)[]) {
  const matched = [...new Set(platforms.map((platform) => nativePlayerFor(platform)).filter(Boolean))];
  return matched.length === 1 ? matched[0] : undefined;
}

export const capabilityUrl = (key: string, gameId: string) => `/games/${gameId}/${key}-play-capability`;
export const capabilitiesUrl = (key: string, ids: string) => `/games/${key}-play-capabilities?ids=${ids}`;
export const sessionsUrl = (key: string, gameId: string) => `/games/${gameId}/${key}-player-sessions`;
export const sessionUrl = (key: string, sessionId: string) => `/${key}-player-sessions/${sessionId}`;
export const saveDataUrl = (key: string, gameId: string) => `/games/${gameId}/${key}-save-data`;

export const fetchNativeCapability = (key: string, gameId: string, init?: RequestInit) =>
  api<NativeRemotePlayCapability>(capabilityUrl(key, gameId), init);

export const fetchNativeCapabilities = (key: string, ids: string, init?: RequestInit) =>
  api<NativeRemotePlayCapability[]>(capabilitiesUrl(key, ids), init);

export const startNativeSession = (key: string, gameId: string) =>
  api<NativeRemotePlayerSession>(sessionsUrl(key, gameId), { method: "POST" });

export const endNativeSession = (key: string, sessionId: string) =>
  api(sessionUrl(key, sessionId), { method: "DELETE" });

export const listSaveData = (key: string, gameId: string, init?: RequestInit) =>
  api<NativeSaveData>(saveDataUrl(key, gameId), init);

export const captureSaveData = (key: string, gameId: string) =>
  api<NativeSaveDataResult>(saveDataUrl(key, gameId), { method: "POST" });

/** Omitting the revision restores the newest one the vault holds. */
export const restoreSaveData = (key: string, gameId: string, revisionId?: string) =>
  api<NativeSaveDataResult>(
    `${saveDataUrl(key, gameId)}/restore${revisionId ? `?revisionId=${revisionId}` : ""}`,
    { method: "POST" });

export const playerStatus = (players: RemotePlayers | null, key: string) => players?.[key];

const stateLabels: Record<string, string> = {
  Available: "Ready to play",
  Disabled: "Playback is turned off",
  UnsupportedPlatform: "No player for this platform",
  UnsupportedFormat: "This file format can’t be played here",
  MissingRom: "No playable file found",
  MissingGame: "No playable file found",
  MissingBaseGame: "The base game is missing",
  MissingCore: "The player component is missing",
  MissingKeys: "Console keys are needed",
  EmulatorUnavailable: "The player is offline",
  RuntimeUnavailable: "The player is offline",
  SourceNotReadOnly: "The source must be read-only",
  AmbiguousMapping: "More than one file could be the game",
  CapacityReached: "Every player slot is in use",
  Expired: "The session expired",
  Cancelled: "The session was cancelled",
  Failed: "The game could not start",
};

/**
 * A readable label for a capability state, used wherever a blocked game explains itself. The API's
 * state names are engineering vocabulary ("UnsupportedPlatform"); the person needs the reason.
 */
export const describeState = (state: string | null | undefined) =>
  state ? stateLabels[state] ?? state.replace(/([a-z])([A-Z])/g, "$1 $2") : "";
