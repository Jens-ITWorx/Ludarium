import { useEffect, useState } from "react";
import { api, clearToken, signInMethods, signInWithPassword, signOut, storeToken } from "../api/client";
import type { Status } from "../api/types";
import type { LocaleController } from "../i18n/locale";
import { BrandMark } from "../components/BrandMark";
export function Login({
  locale,
  onAuthenticated,
}: {
  locale: LocaleController;
  onAuthenticated: (token: string, status: Status) => void;
}) {
  const { language, setLanguage, t } = locale;
  const [token, setToken] = useState("");
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);
  const [showToken, setShowToken] = useState(false);
  const [remember, setRemember] = useState(false);
  // The token is asked for until the server says a password exists: a fresh install has none.
  const [passwordAvailable, setPasswordAvailable] = useState(false);
  const [mode, setMode] = useState<"token" | "password">("token");
  useEffect(() => {
    const controller = new AbortController();
    void signInMethods(controller.signal).then((methods) => {
      if (controller.signal.aborted || !methods.password) return;
      setPasswordAvailable(true);
      setMode("password");
    });
    return () => controller.abort();
  }, []);
  const usePassword = mode === "password";
  const switchMode = (next: "token" | "password") => { setMode(next); setToken(""); setError(""); setShowToken(false); };
  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setBusy(true);
    setError("");
    try {
      if (usePassword) await signInWithPassword(token, remember);
      else storeToken(token.trim(), remember);
      onAuthenticated(usePassword ? "" : token.trim(), await api<Status>("/system/status"));
    } catch (reason) {
      // A password sign-in that got its session but could not open the library must not leave that session behind.
      if (usePassword) signOut();
      else clearToken();
      setError(reason instanceof Error ? reason.message : t("Sign-in failed"));
    } finally {
      setBusy(false);
    }
  }
  return (
    <main className="login-shell">
      <div className="language-toggle login-language-toggle" role="group" aria-label="Language">
        <button className={language === "en" ? "active" : ""} aria-pressed={language === "en"} onClick={() => setLanguage("en")}>EN</button>
        <button className={language === "nl" ? "active" : ""} aria-pressed={language === "nl"} onClick={() => setLanguage("nl")}>NL</button>
      </div>
      <section className="login-story" aria-labelledby="login-story-title">
        <div className="login-logo login-logo-large"><BrandMark size={44} /><b>Ludarium</b></div>
        <p className="login-eyebrow">{t("Your private game library")}</p>
        <h1 id="login-story-title">{t("Every console. One calm place to play.")}</h1>
        <p className="login-intro">
          {t("Rediscover the games you own, jump back into recent sessions and keep every version, save and source accounted for.")}
        </p>
        <div className="login-console-scene" aria-hidden="true">
          <div className="login-console-card login-console-handheld">
            <span className="login-console-screen"><i /><i /><i /></span>
            <span className="login-console-controls"><i /><i /></span>
          </div>
          <div className="login-console-card login-console-disc">
            <span className="login-disc-slot" /><span className="login-disc-light" />
          </div>
          <div className="login-console-card login-console-classic">
            <span className="login-cartridge-slot" />
            <span className="login-classic-controls"><i /><i /><i /></span>
          </div>
        </div>
        <ul className="login-promises" aria-label={t("Ludarium highlights")}>
          <li><span aria-hidden="true">▶</span><b>{t("Play-first")}</b><small>{t("Launch supported games directly")}</small></li>
          <li><span aria-hidden="true">◇</span><b>{t("Source-safe")}</b><small>{t("Libraries always stay read-only")}</small></li>
          <li><span aria-hidden="true">↻</span><b>{t("Resume-ready")}</b><small>{t("Saves stay tied to exact evidence")}</small></li>
        </ul>
      </section>
      <section className="login-card">
        <p className="login-card-kicker">{t("Welcome back")}</p>
        <h2>{t("Open your library")}</h2>
        <p>{t(usePassword ? "Use the password you set for this Ludarium server." : "Use the administrator token configured on your Ludarium server.")}</p>
        <form onSubmit={submit}>
          <label htmlFor="administrator-token">
            <span>{t(usePassword ? "Password" : "Administrator token")}</span>
            <span className="login-token-field">
              <input
                id="administrator-token"
                aria-label={t(usePassword ? "Password" : "Administrator token")}
                type={showToken ? "text" : "password"}
                autoComplete="current-password"
                required
                autoFocus
                value={token}
                onChange={(e) => setToken(e.target.value)}
              />
              <button
                type="button"
                className="login-token-toggle"
                aria-label={t(usePassword ? (showToken ? "Hide password" : "Show password") : showToken ? "Hide token" : "Show token")}
                aria-pressed={showToken}
                onClick={() => setShowToken((visible) => !visible)}
              >
                {t(showToken ? "Hide" : "Show")}
              </button>
            </span>
            <small>{remember
              ? t("Kept on this device until you sign out. Choose this only on a device you trust.")
              : t("Kept only for this browser tab and cleared when you sign out.")}</small>
          </label>
          <label className="login-remember">
            <input type="checkbox" checked={remember} onChange={(event) => setRemember(event.target.checked)} />
            <span>{t("Stay signed in on this device")}</span>
          </label>
          {error && (
            <p className="error" role="alert">
              {error}
            </p>
          )}
          <button type="submit" className="primary login-submit" disabled={busy || !token.trim()}>
            {busy ? t("Checking…") : t("Open Ludarium")}
          </button>
          {passwordAvailable && (
            <button type="button" className="login-mode-switch" onClick={() => switchMode(usePassword ? "token" : "password")}>
              {t(usePassword ? "Sign in with the administrator token" : "Sign in with your password")}
            </button>
          )}
        </form>
        <div className="login-trust-note">
          <span aria-hidden="true">✓</span>
          <p><b>{t("Private by design")}</b><small>{t("No cloud account, telemetry or external login required.")}</small></p>
        </div>
      </section>
    </main>
  );
}
