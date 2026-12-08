import { lazy } from "react";

/**
 * The players load only when playback starts.
 *
 * Home and the game detail imported both players statically, so every visit to Home downloaded the
 * remote-player client (its stream view, save vault and controls) before anyone pressed Play.
 */
export const NativeRemotePlayer = lazy(() => import("./NativeRemotePlayer").then((module) => ({ default: module.NativeRemotePlayer })));
export const BrowserPlayer = lazy(() => import("./BrowserPlayer").then((module) => ({ default: module.BrowserPlayer })));
