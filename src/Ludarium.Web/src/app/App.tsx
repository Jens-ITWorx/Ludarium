import { lazy, Suspense, useEffect, useMemo, useState } from "react";
import { api, readToken, signOut } from "../api/client";
import { clearSharedRequests } from "../api/sharedRequests";
import type { Status } from "../api/types";
import { parseRoute } from "./routes";
import type { Route } from "./routes";
import { AppShell } from "./AppShell";
import { Login } from "./Login";
import { Loading } from "../components/Overlay";
import { RouteErrorBoundary } from "../components/RouteErrorBoundary";
import { useLocaleDocument } from "../i18n/locale";

// Created per generation: React keeps a lazy component's failed import for good, so retrying a route
// whose chunk failed to download needs a fresh lazy component rather than the cached rejection.
function createPages() {
  return {
    Home: lazy(() => import("../features/home/Home").then((module) => ({ default: module.Home }))),
    LibraryWorkspace: lazy(() => import("../features/library/LibraryWorkspace").then((module) => ({ default: module.LibraryWorkspace }))),
    Attention: lazy(() => import("../features/attention/Attention").then((module) => ({ default: module.Attention }))),
    Activity: lazy(() => import("../features/activity/Activity").then((module) => ({ default: module.Activity }))),
    Settings: lazy(() => import("../features/settings/Settings").then((module) => ({ default: module.Settings }))),
    Wishlist: lazy(() => import("../features/wishlist/Wishlist").then((module) => ({ default: module.Wishlist }))),
  };
}
export function App() {
  const locale = useLocaleDocument();
  const [authenticated, setAuthenticated] = useState(
    () => !!readToken(),
  );
  const [route, setRoute] = useState<Route>(parseRoute);
  const [status, setStatus] = useState<Status | null>(null);
  const [error, setError] = useState("");
  const [pageGeneration, setPageGeneration] = useState(0);
  const { Home, LibraryWorkspace, Attention, Activity, Settings, Wishlist } = useMemo(createPages, [pageGeneration]);
  const refresh = () =>
    api<Status>("/system/status")
      .then((next) => { setStatus(next); setError(""); })
      .catch((e) => setError(e.message));
  useEffect(() => {
    const change = () => setRoute(parseRoute());
    const unauthorized = () => setAuthenticated(false);
    addEventListener("hashchange", change);
    addEventListener("popstate", change);
    addEventListener("ludarium:unauthorized", unauthorized);
    return () => {
      removeEventListener("hashchange", change);
      removeEventListener("popstate", change);
      removeEventListener("ludarium:unauthorized", unauthorized);
    };
  }, []);
  useEffect(() => {
    const apply = () => {
      const preference = localStorage.getItem("ludarium.theme") || "system";
      document.documentElement.dataset.theme =
        preference === "system"
          ? matchMedia("(prefers-color-scheme: light)").matches
            ? "light"
            : "dark"
          : preference;
    };
    apply();
    addEventListener("ludarium:theme", apply);
    // On "System" the preference is the operating system's, which can change while Ludarium is open.
    const system = matchMedia("(prefers-color-scheme: light)");
    system.addEventListener("change", apply);
    return () => {
      removeEventListener("ludarium:theme", apply);
      system.removeEventListener("change", apply);
    };
  }, []);
  useEffect(() => {
    if (authenticated) void refresh();
  }, [authenticated]);
  const pageDetail = route.page === "Library" && ["games", "files", "windows"].includes(route.section) ? undefined : route.id;
  useEffect(() => {
    // Games and files open over their results. Changing only that drawer preserves the reading position.
    window.scrollTo({ top: 0, left: 0, behavior: "auto" });
  }, [authenticated, route.page, route.section, pageDetail, route.filter, route.playable]);
  if (!authenticated)
    return (
      <Login
        locale={locale}
        onAuthenticated={(_, next) => {
          setStatus(next);
          setAuthenticated(true);
        }}
      />
    );
  const content = {
    Home: <Home status={status} refresh={refresh} statusError={error} />,
    Library: <LibraryWorkspace route={route} />,
    Wishlist: <Wishlist />,
    Attention: <Attention section={route.section} refreshStatus={refresh} />,
    Activity: <Activity section={route.section} />,
    Settings: <Settings section={route.section} />,
  }[route.page];
  return (
    <AppShell
      locale={locale}
      route={route}
      status={status}
      onSignOut={() => {
        signOut();
        clearSharedRequests();
        setAuthenticated(false);
      }}
    >
      {error && (
        <p className="error" role="alert">
          Could not refresh archive status. {error}
        </p>
      )}
      {/* Keyed by page so navigating away from a failed workspace starts the next one clean. */}
      <RouteErrorBoundary key={route.page} area={route.page} onRetry={() => setPageGeneration((value) => value + 1)}>
        <Suspense fallback={<Loading />}>{content}</Suspense>
      </RouteErrorBoundary>
    </AppShell>
  );
}
