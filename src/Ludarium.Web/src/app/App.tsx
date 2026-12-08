import { lazy, Suspense, useEffect, useState } from "react";
import { api, clearToken, readToken } from "../api/client";
import type { Status } from "../api/types";
import { parseRoute } from "./routes";
import type { Route } from "./routes";
import { AppShell } from "./AppShell";
import { Login } from "./Login";
import { Loading } from "../components/Overlay";
import { useLocaleDocument } from "../i18n/locale";

const Home = lazy(() => import("../features/home/Home").then((module) => ({ default: module.Home })));
const LibraryWorkspace = lazy(() => import("../features/library/LibraryWorkspace").then((module) => ({ default: module.LibraryWorkspace })));
const Attention = lazy(() => import("../features/attention/Attention").then((module) => ({ default: module.Attention })));
const Activity = lazy(() => import("../features/activity/Activity").then((module) => ({ default: module.Activity })));
const Settings = lazy(() => import("../features/settings/Settings").then((module) => ({ default: module.Settings })));
const Wishlist = lazy(() => import("../features/wishlist/Wishlist").then((module) => ({ default: module.Wishlist })));
export function App() {
  const locale = useLocaleDocument();
  const [authenticated, setAuthenticated] = useState(
    () => !!readToken(),
  );
  const [route, setRoute] = useState<Route>(parseRoute);
  const [status, setStatus] = useState<Status | null>(null);
  const [error, setError] = useState("");
  const refresh = () =>
    api<Status>("/system/status")
      .then(setStatus)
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
  useEffect(() => {
    // Hash navigation has no matching document anchors, so browsers otherwise
    // retain the previous workspace's scroll position.
    window.scrollTo({ top: 0, left: 0, behavior: "auto" });
  }, [authenticated, route.page, route.section, route.id, route.filter]);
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
    Home: <Home status={status} refresh={refresh} />,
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
        clearToken();
        setAuthenticated(false);
      }}
    >
      {error && (
        <p className="error" role="alert">
          Could not refresh archive status. {error}
        </p>
      )}
      <Suspense fallback={<Loading />}>{content}</Suspense>
    </AppShell>
  );
}
