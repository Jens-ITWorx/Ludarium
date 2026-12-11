import { useEffect, useRef, useState } from "react";
import type { ReactNode } from "react";
import type { Status } from "../api/types";
import { href } from "./routes";
import type { PrimaryRoute, Route } from "./routes";
import { Icon } from "../components/Icon";
import { GlobalSearch } from "../components/GlobalSearch";
import { GamepadNavigation } from "../components/GamepadNavigation";
import { platformName } from "../api/client";
import type { LocaleController } from "../i18n/locale";
import { inertOutside, trapTab } from "../components/modal";
import { BrandMark } from "../components/BrandMark";

type ShellNavItem = {
  page: PrimaryRoute;
  label: string;
  icon: "home" | "library" | "wishlist" | "attention" | "activity" | "settings";
  section?: string;
};

const playItems: ShellNavItem[] = [
  { page: "Home", label: "Home", icon: "home" },
  { page: "Library", label: "Library", icon: "library", section: "games" },
  { page: "Wishlist", label: "Wishlist", icon: "wishlist" },
];
const organizeItems: ShellNavItem[] = [
  { page: "Library", label: "Platforms", icon: "library", section: "platforms" },
  { page: "Library", label: "Collections", icon: "library", section: "collections" },
];
const operationsItems: ShellNavItem[] = [
  { page: "Attention", label: "Attention", icon: "attention", section: "decisions" },
  { page: "Activity", label: "Activity", icon: "activity", section: "scans" },
  { page: "Settings", label: "Settings", icon: "settings", section: "libraries" },
];
const navDescriptions: Record<string, string> = {
  platforms: "Browse console families",
  collections: "Curated and smart sets",
  windows: "Inspect installers safely",
  files: "Inspect source evidence",
  decisions: "Resolve items that need you",
  scans: "Scans, jobs and exports",
  repair: "Why a game will not start",
  libraries: "Libraries, players and preferences",
};

function itemHref(item: ShellNavItem) {
  return href(item.page, item.section);
}

function itemActive(route: Route, item: ShellNavItem) {
  if (route.page !== item.page) return false;
  if (!item.section) return true;
  // Library and Settings both expose several destinations under one page.
  if (item.page !== "Library" && item.page !== "Settings") return true;
  if (item.page === "Settings" && item.section === "libraries")
    return route.section !== "repair";
  return route.section === item.section;
}

const sectionLabels: Partial<Record<PrimaryRoute, Record<string, string>>> = {
  Library: { games: "Games", collections: "Collections", platforms: "Platforms", windows: "Windows installers", files: "Files · Advanced" },
  Wishlist: { all: "All wishes" },
  // The same words as the tabs on each page: a breadcrumb that says "Review center" above a tab
  // that says "Needs action" reads as two different places.
  Attention: {
    all: "All", decisions: "Needs action", findings: "Findings", incomplete: "Missing or incomplete",
    changed: "Changed or damaged", unknown: "Unknown", duplicates: "Duplicate space",
    deferred: "Deferred", resolved: "Resolved history",
  },
  Activity: { scans: "Scans", history: "History", snapshots: "Snapshots", exports: "Exports" },
  Settings: {
    libraries: "Libraries", scanning: "Scanning", repair: "Playability & naming", catalogs: "Catalog sources",
    platforms: "Platforms", firmware: "Firmware & keys", artwork: "Cover quality", appearance: "Appearance", signin: "Sign-in",
    system: "System & diagnostics", advanced: "Advanced",
  },
};
export function AppShell({
  locale,
  route,
  status,
  onSignOut,
  children,
}: {
  locale: LocaleController;
  route: Route;
  status: Status | null;
  onSignOut: () => void;
  children: ReactNode;
}) {
  const [search, setSearch] = useState(false);
  const { language, setLanguage, t } = locale;
  const [mobileMore, setMobileMore] = useState(false);
  const searchTrigger = useRef<HTMLButtonElement | null>(null);
  const openSearch = (source: HTMLButtonElement) => {
    searchTrigger.current = source;
    setSearch(true);
  };
  const mobileMoreButton = useRef<HTMLButtonElement>(null);
  const mobileMoreClose = useRef<HTMLButtonElement>(null);
  const mobileMoreSheet = useRef<HTMLElement>(null);
  useEffect(() => {
    const key = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "k") {
        e.preventDefault();
        if (!search) {
          searchTrigger.current = null;
          setSearch(true);
        }
      }
      if (e.key === "Escape") setSearch(false);
    };
    addEventListener("keydown", key);
    return () => removeEventListener("keydown", key);
  }, [search]);
  useEffect(() => {
    if (!mobileMore) return;
    const close = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        setMobileMore(false);
        setTimeout(() => mobileMoreButton.current?.focus(), 0);
        return;
      }
      trapTab(event, mobileMoreSheet.current);
    };
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = "hidden";
    const layer = mobileMoreSheet.current?.parentElement;
    const restore = layer ? inertOutside(layer) : () => undefined;
    addEventListener("keydown", close);
    setTimeout(() => mobileMoreClose.current?.focus(), 0);
    return () => {
      document.body.style.overflow = previousOverflow;
      removeEventListener("keydown", close);
      restore();
    };
  }, [mobileMore]);
  const lastScanAt = status?.lastIncrementalScanAt || status?.lastFullScanAt;
  const scanAgeDays = lastScanAt
    ? Math.max(0, Math.floor((Date.now() - new Date(lastScanAt).getTime()) / 86_400_000))
    : null;
  const scanIsStale = scanAgeDays !== null && scanAgeDays >= 7;
  const openAttentionRecords = status?.openReviewRecords ?? status?.openReviews ?? 0;
  const currentSection = sectionLabels[route.page]?.[route.section];
  const contextualLabel = route.id
    ? route.section === "games" ? "Game details" : route.section === "collections" ? "Collection" : currentSection
    : route.filter ? platformName(route.filter) : currentSection;
  const renderNavItem = (item: ShellNavItem) => {
    const active = itemActive(route, item);
    return (
      <div className="nav-group" key={`${item.page}:${item.section ?? "root"}`}>
        <a className={active ? "active" : ""} aria-current={active ? "page" : undefined} href={itemHref(item)}>
          <Icon name={item.icon} />
          <span>{t(item.label)}</span>
          {/* A critical finding with no decision beside it used to hide the badge altogether. */}
          {item.page === "Attention" && !!(openAttentionRecords || status?.criticalFindings) && (
            <i title={`${status?.criticalFindings || 0} critical; ${openAttentionRecords} open review records`}>
              {status?.criticalFindings ? status.criticalFindings : openAttentionRecords > 99 ? "99+" : openAttentionRecords}
            </i>
          )}
        </a>
      </div>
    );
  };
  return (
    <div className={`app-shell page-${route.page.toLowerCase()}`}>
      {/* Hash routing owns the URL fragment, so the link moves focus itself instead of navigating. */}
      <a className="skip-link" href="#content" onClick={(event) => {
        event.preventDefault();
        // Lands on the page itself — its heading when it has one — rather than on the top bar,
        // which would leave the search, language and account controls still to tab past.
        const page = document.getElementById("content");
        const heading = page?.querySelector<HTMLElement>("h1");
        const target = heading ?? page;
        if (!target) return;
        if (target === heading && !heading.hasAttribute("tabindex")) heading.tabIndex = -1;
        target.focus();
        target.scrollIntoView({ block: "start" });
      }}>Skip to content</a>
      <aside aria-label="Sidebar">
        <a className="brand" href={href("Home")} aria-label="Ludarium Home">
          <BrandMark size={36} className="brand-mark" />
          <span>
            <b>Ludarium</b>
            <small>Your private game library</small>
          </span>
        </a>
        <nav aria-label="Primary navigation">
          <span className="nav-section-label">{t("Play")}</span>
          {playItems.map(renderNavItem)}
          <span className="nav-section-label">{t("Organize")}</span>
          {organizeItems.map(renderNavItem)}
          <span className="nav-section-label">{t("Operations")}</span>
          {operationsItems.map(renderNavItem)}
        </nav>
        <div className="safety-note">
          <span className="safety-orbit"><i /></span>
          <p>
            <b>Libraries protected</b>
            <small>All source mounts are read-only</small>
          </p>
        </div>
      </aside>
      <main>
        <header className={`topbar topbar-${route.page.toLowerCase()}`}>
          <nav className="shell-breadcrumb" aria-label="Breadcrumb">
            {route.page === "Home" ? (
              <span aria-current="page"><i />Home</span>
            ) : (
              <>
                <a href={href("Home")}>Home</a><b aria-hidden="true">/</b>
                {contextualLabel && contextualLabel !== route.page ? (
                  <><a href={href(route.page)}>{route.page}</a><b aria-hidden="true">/</b><span aria-current="page">{contextualLabel}</span></>
                ) : <span aria-current="page">{route.page}</span>}
              </>
            )}
          </nav>
          <button
            className="global-search"
            onClick={(event) => openSearch(event.currentTarget)}
          >
            <Icon name="search" />
            <span>Search games, files or paths</span>
            <kbd>
              {navigator.platform.toLowerCase().includes("mac")
                ? "⌘ K"
                : "Ctrl K"}
            </kbd>
          </button>
          <span className={`scan-state ${status ? "" : "pending"}`}>
            <i className={status?.activeScans ? "active" : scanIsStale ? "stale" : status ? "" : "pending"} />
            {!status
              ? "Checking library…"
              : status.activeScans
                ? `${status.activeScans} scanning`
                : scanIsStale
                  ? `Quick scan due · ${scanAgeDays}d ago`
                  : "Library ready"}
          </span>
          <GamepadNavigation />
          <div className="language-toggle" role="group" aria-label="Language">
            <button className={language === "en" ? "active" : ""} aria-pressed={language === "en"} onClick={() => setLanguage("en")}>EN</button>
            <button className={language === "nl" ? "active" : ""} aria-pressed={language === "nl"} onClick={() => setLanguage("nl")}>NL</button>
          </div>
          <AccountMenu language={language} setLanguage={setLanguage} onSignOut={onSignOut} />
        </header>
        <div className="page" id="content" tabIndex={-1}>{children}</div>
      </main>
      <nav className="mobile-nav" aria-label="Primary navigation">
        {playItems.slice(0, 2).map((item) => {
          const active = itemActive(route, item);
          return <a key={item.page} className={active ? "active" : ""} aria-current={active ? "page" : undefined} href={itemHref(item)}><Icon name={item.icon} /><span>{item.label}</span></a>;
        })}
        <button className="mobile-search-action" onClick={(event) => openSearch(event.currentTarget)} aria-label="Search Ludarium"><Icon name="search" /><span>Search</span></button>
        <a className={route.page === "Wishlist" ? "active" : ""} aria-current={route.page === "Wishlist" ? "page" : undefined} href={href("Wishlist")}><Icon name="wishlist" /><span>Wishlist</span></a>
        <button ref={mobileMoreButton} className={mobileMore || ["Attention", "Activity", "Settings"].includes(route.page) || (route.page === "Library" && ["platforms", "collections", "windows", "files"].includes(route.section)) ? "active" : ""} aria-expanded={mobileMore} aria-controls="mobile-more-menu" onClick={() => setMobileMore(true)}><Icon name="menu" /><span>More</span></button>
      </nav>
      {mobileMore && (
        <div className="mobile-more-layer" onMouseDown={(event) => {
          if (event.currentTarget === event.target) {
            setMobileMore(false);
            setTimeout(() => mobileMoreButton.current?.focus(), 0);
          }
        }}>
          <section ref={mobileMoreSheet} id="mobile-more-menu" className="mobile-more-sheet" role="dialog" aria-modal="true" aria-labelledby="mobile-more-title">
            <header><div><span>Navigate</span><h2 id="mobile-more-title">More in Ludarium</h2></div><button ref={mobileMoreClose} className="icon-button" aria-label="Close navigation menu" onClick={() => { setMobileMore(false); setTimeout(() => mobileMoreButton.current?.focus(), 0); }}>×</button></header>
            <nav aria-label="More navigation">
              {[...organizeItems, ...operationsItems].map((item) => {
                const active = itemActive(route, item);
                return <a key={`${item.page}:${item.section}`} className={active ? "active" : ""} aria-current={active ? "page" : undefined} href={itemHref(item)} onClick={() => setMobileMore(false)}><Icon name={item.icon} /><span><b>{t(item.label)}</b><small>{t(navDescriptions[item.section ?? ""] ?? "")}</small></span>{item.page === "Attention" && !!(openAttentionRecords || status?.criticalFindings) && <i>{Math.max(status?.criticalFindings || 0, openAttentionRecords) > 99 ? "99+" : status?.criticalFindings || openAttentionRecords}</i>}</a>;
              })}
            </nav>
          </section>
        </div>
      )}
      <GlobalSearch
        open={search}
        returnFocus={searchTrigger.current}
        onClose={() => setSearch(false)}
      />
    </div>
  );
}

type ThemePreference = "system" | "light" | "dark";
const themeChoices: Array<[ThemePreference, string]> = [["system", "System"], ["light", "Light"], ["dark", "Dark"]];
const readTheme = (): ThemePreference => {
  try {
    const value = localStorage.getItem("ludarium.theme");
    return value === "light" || value === "dark" ? value : "system";
  } catch {
    return "system";
  }
};

/**
 * The account control. It used to sign out on a single click — the most consequential action in the
 * top bar sat on the control people press to see who they are. It now opens a small panel with the
 * theme, the language and a deliberate sign-out.
 */
function AccountMenu({ language, setLanguage, onSignOut }: {
  language: LocaleController["language"];
  setLanguage: LocaleController["setLanguage"];
  onSignOut: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [theme, setTheme] = useState<ThemePreference>(readTheme);
  const button = useRef<HTMLButtonElement>(null);
  const panel = useRef<HTMLDivElement>(null);
  const close = (restoreFocus = true) => {
    setOpen(false);
    if (restoreFocus) setTimeout(() => button.current?.focus(), 0);
  };
  useEffect(() => {
    if (!open) return;
    setTheme(readTheme());
    setTimeout(() => panel.current?.querySelector<HTMLElement>("button")?.focus(), 0);
    const key = (event: KeyboardEvent) => {
      if (event.key === "Escape") { event.stopPropagation(); close(); }
    };
    const pointer = (event: PointerEvent) => {
      const target = event.target as Node;
      if (!panel.current?.contains(target) && !button.current?.contains(target)) close(false);
    };
    const focus = (event: FocusEvent) => {
      const target = event.target as Node | null;
      if (target && !panel.current?.contains(target) && !button.current?.contains(target)) setOpen(false);
    };
    addEventListener("keydown", key, true);
    addEventListener("pointerdown", pointer);
    addEventListener("focusin", focus);
    return () => {
      removeEventListener("keydown", key, true);
      removeEventListener("pointerdown", pointer);
      removeEventListener("focusin", focus);
    };
  }, [open]);
  const chooseTheme = (next: ThemePreference) => {
    try { localStorage.setItem("ludarium.theme", next); } catch { /* storage unavailable: the choice lasts this session */ }
    setTheme(next);
    dispatchEvent(new Event("ludarium:theme"));
  };
  return (
    <div className="account-menu">
      <button ref={button} className="avatar on-dark" aria-label="Account and preferences" aria-expanded={open} aria-controls="account-panel" onClick={() => (open ? close() : setOpen(true))}>
        LA
      </button>
      {open && (
        <div ref={panel} id="account-panel" className="account-panel" role="region" aria-label="Account and preferences">
          <div className="account-identity">
            <span className="avatar on-dark" aria-hidden="true">LA</span>
            <span><b>Local administrator</b><small>Signed in with this server’s token</small></span>
          </div>
          <div className="account-group" role="group" aria-label="Theme">
            <span>Theme</span>
            <div className="account-segments">
              {themeChoices.map(([value, label]) => (
                <button key={value} className={theme === value ? "active" : ""} aria-pressed={theme === value} onClick={() => chooseTheme(value)}>{label}</button>
              ))}
            </div>
          </div>
          <div className="account-group" role="group" aria-label="Language">
            <span>Language</span>
            <div className="account-segments">
              <button className={language === "en" ? "active" : ""} aria-pressed={language === "en"} onClick={() => setLanguage("en")} data-l10n="off" lang="en">English</button>
              <button className={language === "nl" ? "active" : ""} aria-pressed={language === "nl"} onClick={() => setLanguage("nl")} data-l10n="off" lang="nl">Nederlands</button>
            </div>
          </div>
          <button className="account-sign-out" onClick={() => { setOpen(false); onSignOut(); }}>
            Sign out
          </button>
        </div>
      )}
    </div>
  );
}
