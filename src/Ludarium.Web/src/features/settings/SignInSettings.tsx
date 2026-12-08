import { useEffect, useState } from "react";
import { api, clearToken } from "../../api/client";
import { LoadFailure, Loading } from "../../components/Overlay";

type SignInState = {
  passwordSet: boolean;
  signedInWith: "token" | "password";
  sessions: Array<{ id: string; createdAt: string; expiresAt: string; remembered: boolean; current: boolean }>;
};

/**
 * The administrator's own password (ADR 0093). The first one is set while signed in with the token;
 * after that the sign-in screen asks for the password and keeps the token as the way back in.
 */
export function SignInSettings() {
  const [state, setState] = useState<SignInState | null>(null);
  const [loadError, setLoadError] = useState("");
  const [reloadVersion, setReloadVersion] = useState(0);
  const [current, setCurrent] = useState("");
  const [next, setNext] = useState("");
  const [repeat, setRepeat] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");

  useEffect(() => {
    let active = true;
    setLoadError("");
    api<SignInState>("/auth/sessions")
      .then((loaded) => { if (active) setState(loaded); })
      .catch((reason) => { if (active) setLoadError(reason instanceof Error ? reason.message : "Sign-in settings couldn’t be loaded"); });
    return () => { active = false; };
  }, [reloadVersion]);

  if (loadError) return <LoadFailure title="Sign-in settings couldn’t be loaded" text={loadError} onRetry={() => setReloadVersion((value) => value + 1)} />;
  if (!state) return <Loading />;

  const withPassword = state.signedInWith === "password";
  // Both actions end this browser's own session when it is one, so it returns to the sign-in screen.
  const leaveIfSession = () => {
    if (!withPassword) return;
    clearToken();
    dispatchEvent(new Event("ludarium:unauthorized"));
  };

  async function save(event: React.FormEvent) {
    event.preventDefault();
    setError("");
    setMessage("");
    if (next !== repeat) { setError("The two passwords are not the same."); return; }
    setBusy(true);
    try {
      await api("/auth/password", { method: "PUT", body: JSON.stringify({ newPassword: next, currentPassword: withPassword ? current : null }) });
      setCurrent(""); setNext(""); setRepeat("");
      setState((value) => value && { ...value, passwordSet: true, sessions: [] });
      setMessage("Password set. Every device was signed out.");
      leaveIfSession();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "The password was not changed");
    } finally {
      setBusy(false);
    }
  }

  async function signOutEverywhere() {
    setError("");
    setMessage("");
    setBusy(true);
    try {
      await api("/auth/sessions", { method: "DELETE" });
      setState((value) => value && { ...value, sessions: [] });
      setMessage("Every device was signed out.");
      leaveIfSession();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : "The request could not be completed. Try again in a moment.");
    } finally {
      setBusy(false);
    }
  }

  const devices = state.sessions.length;
  return (
    <>
      <div className="section-heading">
        <div>
          <h2>Sign-in</h2>
          <p>Sign in with a password of your own. The administrator token keeps working for scripts, and gets you back in if you forget the password.</p>
        </div>
      </div>
      <p className="notice">{state.passwordSet ? "A password is set." : "No password is set. You sign in with the administrator token."}</p>
      <form className="settings-form" onSubmit={save}>
        {withPassword && (
          <label className="field">
            <span>Current password</span>
            <input id="signin-current-password" type="password" autoComplete="current-password" required value={current} onChange={(event) => setCurrent(event.target.value)} />
          </label>
        )}
        <label className="field">
          <span>New password</span>
          <input id="signin-new-password" type="password" autoComplete="new-password" required aria-describedby="signin-password-rule" value={next} onChange={(event) => setNext(event.target.value)} />
        </label>
        <p className="field-hint" id="signin-password-rule">At least 12 characters. Only a hash of it is stored.</p>
        <label className="field">
          <span>Repeat the new password</span>
          <input id="signin-repeat-password" type="password" autoComplete="new-password" required value={repeat} onChange={(event) => setRepeat(event.target.value)} />
        </label>
        {state.passwordSet && <p className="field-hint">Changing the password signs out every device, this one included.</p>}
        {error && <p className="error" role="alert">{error}</p>}
        {message && <p className="notice" role="status">{message}</p>}
        <button type="submit" className="primary" disabled={busy || !next || !repeat}>
          {busy ? "Saving…" : state.passwordSet ? "Change password" : "Set password"}
        </button>
      </form>
      {state.passwordSet && (
        <>
          <div className="section-heading signin-devices">
            <div>
              <h2>Signed-in devices</h2>
              <p>{devices === 0 ? "Nobody is signed in with the password." : devices === 1 ? "Signed in on 1 device." : `Signed in on ${devices} devices.`}</p>
            </div>
            {devices > 0 && <button type="button" className="secondary" disabled={busy} onClick={() => void signOutEverywhere()}>Sign out everywhere</button>}
          </div>
        </>
      )}
    </>
  );
}
