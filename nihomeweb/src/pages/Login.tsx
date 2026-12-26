import { useState, useEffect, useLayoutEffect, useRef, type FormEvent } from "react";
import { Link, Navigate, useLocation, type Location } from "react-router-dom";
import { Phone, Lock, ArrowRight } from "lucide-react";
import { SessionRestore } from "@/components/auth/ProtectedRoute";
import Layout from "@/components/layout/Layout";
import { TwoFactorStep } from "@/components/auth/TwoFactorStep";
import { useToast } from "@/hooks/use-toast";
import { useI18n, translateError } from "@/lib/i18n";
import { isAdminRole } from "@/lib/auth";
import { useAppDispatch, useAppSelector } from "@/store";
import { clearError, googleLoginThunk, loginThunk, signedIn } from "@/store/authSlice";
import { authApi, type AuthResponse, type TwoFactorChallenge } from "@/services/authApi";
import { canRestoreSession } from "@/lib/session";

type GoogleCallback = { code: string | null; state: string | null; error: string | null };
const returnKey = "nicon_google_return";

function readGoogleCallback(): GoogleCallback | null {
  const query = new URLSearchParams(window.location.search);
  if (!query.has("code") && !query.has("error") && !query.has("state")) return null;
  return { code: query.get("code"), state: query.get("state"), error: query.get("error") };
}

function readGoogleReturn(): Location | undefined {
  try {
    const saved = sessionStorage.getItem(returnKey);
    if (!saved) return undefined;
    const candidate = JSON.parse(saved) as Location;
    if (
      typeof candidate?.pathname !== "string" ||
      typeof candidate.search !== "string" ||
      typeof candidate.hash !== "string"
    )
      return undefined;
    return candidate;
  } catch {
    return undefined;
  }
}

const Login = ({
  callback,
  googleReturn,
}: {
  callback?: GoogleCallback;
  googleReturn?: Location;
}) => {
  const from = (useLocation().state?.from as Location | undefined) ?? googleReturn;
  const dispatch = useAppDispatch();
  const { toast } = useToast();
  const { t } = useI18n();
  const { user, loading, error } = useAppSelector((s) => s.auth);
  const [identifier, setIdentifier] = useState("");
  const [password, setPassword] = useState("");
  const [challenge, setChallenge] = useState<TwoFactorChallenge | null>(null);
  const [expired, setExpired] = useState(false);
  const [googleEnabled, setGoogleEnabled] = useState(false);
  const [googleBusy, setGoogleBusy] = useState(!!callback);
  const [googleError, setGoogleError] = useState<string | null>(null);
  const callbackHandled = useRef(false);
  const passwordRef = useRef<HTMLInputElement>(null);
  const returningToPassword = useRef(false);
  const recoveryCodesLeft = useRef<number | null>(null);

  useEffect(() => {
    if (user && identifier) {
      const count = recoveryCodesLeft.current;
      toast({
        title: t("auth.login.toast.title"),
        description:
          count === null
            ? `${t("auth.login.toast.hello")} ${user.fullName}`
            : count === 0
              ? t("auth.twoFactor.recovery.none")
              : t("auth.twoFactor.recovery.left", { count }),
      });
    }
  }, [user, identifier, toast, t]);

  useEffect(() => {
    dispatch(clearError());
  }, [dispatch]);

  useEffect(() => {
    let active = true;
    void authApi.googleConfig().then(
      ({ data }) => {
        if (active) setGoogleEnabled(data.enabled);
      },
      () => {},
    );
    return () => {
      active = false;
    };
  }, []);

  useEffect(() => {
    if (!callback || callbackHandled.current) return;
    callbackHandled.current = true;
    if (user || !callback.code || !callback.state || callback.error) {
      if (!user)
        setGoogleError(
          callback.error === "access_denied" ? "auth.google.cancelled" : "auth.google.denied",
        );
      setGoogleBusy(false);
      return;
    }
    void dispatch(googleLoginThunk(callback.code, callback.state)).then((next) => {
      if (next) setChallenge(next);
      setGoogleBusy(false);
    });
  }, [callback, dispatch, user]);

  const startGoogle = async () => {
    if (loading || googleBusy) return;
    setExpired(false);
    setGoogleError(null);
    dispatch(clearError());
    setGoogleBusy(true);
    try {
      const { data } = await authApi.googleStart();
      try {
        if (from) sessionStorage.setItem(returnKey, JSON.stringify(from));
        else sessionStorage.removeItem(returnKey);
      } catch {
        // Login works without retaining the return page.
      }
      window.location.assign(data.authorizationUrl);
    } catch {
      setGoogleError("auth.google.unavailable");
      setGoogleBusy(false);
    }
  };

  useEffect(() => {
    if (!challenge && returningToPassword.current) {
      passwordRef.current?.focus();
      returningToPassword.current = false;
    }
  }, [challenge]);

  const submit = async (e: FormEvent<HTMLFormElement>) => {
    e.preventDefault();
    if (loading || googleBusy) return;
    setGoogleError(null);
    setExpired(false);
    const next = await dispatch(loginThunk({ identifier, password }));
    if (next) {
      setPassword("");
      setChallenge(next);
    }
  };

  const backToPassword = (challengeExpired = false) => {
    returningToPassword.current = true;
    setExpired(challengeExpired);
    setChallenge(null);
  };

  const completeSignIn = (auth: AuthResponse) => {
    recoveryCodesLeft.current = auth.recoveryCodesLeft ?? null;
    dispatch(signedIn(auth));
  };

  if (user) {
    const home = isAdminRole(user.role) ? "/admin" : "/profile";
    const destination =
      from?.pathname?.startsWith("/") &&
      !from.pathname.startsWith("//") &&
      !from.pathname.startsWith("/\\") &&
      from.pathname !== "/login"
        ? from
        : home;
    return <Navigate to={destination} replace />;
  }

  return (
    <Layout>
      <section className="min-h-screen pt-32 pb-20 bg-gradient-soft relative overflow-hidden">
        <div className="absolute -top-40 -right-40 w-[500px] h-[500px] bg-primary/15 rounded-full blur-3xl" />
        <div className="absolute -bottom-40 -left-40 w-[500px] h-[500px] bg-accent-orange/15 rounded-full blur-3xl" />

        <div className="container-custom relative">
          <div className="max-w-md mx-auto bg-card border border-border rounded-3xl p-8 lg:p-10 shadow-elegant">
            <p className="eyebrow text-primary mb-5 justify-center">{t("auth.login.eyebrow")}</p>
            {challenge ? (
              <TwoFactorStep
                challenge={challenge}
                onBack={backToPassword}
                onSignedIn={completeSignIn}
              />
            ) : (
              <>
                <h1 className="font-display text-3xl md:text-4xl font-extrabold text-center mb-3 tracking-tight">
                  {t("auth.login.titleA")}{" "}
                  <span className="text-gradient-primary">{t("auth.login.titleB")}</span>
                </h1>
                <p className="text-center text-muted-foreground text-sm mb-8">
                  {t("auth.login.desc")}
                </p>

                <form onSubmit={submit} className="space-y-4">
                  <div className="space-y-2">
                    <label htmlFor="login-identifier" className="block text-sm font-medium">
                      {t("auth.phoneWithEmail")}
                    </label>
                    <div className="relative">
                      <Phone
                        aria-hidden="true"
                        className="w-4 h-4 absolute left-5 top-1/2 -translate-y-1/2 text-muted-foreground"
                      />
                      <input
                        id="login-identifier"
                        required
                        type="text"
                        autoComplete="username"
                        value={identifier}
                        onChange={(e) => setIdentifier(e.target.value)}
                        placeholder={t("auth.phoneWithEmail")}
                        className="w-full bg-secondary rounded-full pl-12 pr-5 py-3.5 text-sm border border-transparent focus:border-primary focus:bg-background outline-none transition"
                      />
                    </div>
                  </div>
                  <div className="space-y-2">
                    <label htmlFor="login-password" className="block text-sm font-medium">
                      {t("auth.password")}
                    </label>
                    <div className="relative">
                      <Lock
                        aria-hidden="true"
                        className="w-4 h-4 absolute left-5 top-1/2 -translate-y-1/2 text-muted-foreground"
                      />
                      <input
                        ref={passwordRef}
                        id="login-password"
                        required
                        type="password"
                        autoComplete="current-password"
                        value={password}
                        onChange={(e) => setPassword(e.target.value)}
                        placeholder={t("auth.password")}
                        className="w-full bg-secondary rounded-full pl-12 pr-5 py-3.5 text-sm border border-transparent focus:border-primary focus:bg-background outline-none transition"
                      />
                    </div>
                  </div>
                  {(expired || error || googleError) && (
                    <p role="alert" className="text-sm text-destructive">
                      {expired
                        ? t("auth.signIn.expired")
                        : googleError
                          ? t(googleError)
                          : translateError(t, error ?? "")}
                    </p>
                  )}
                  <button
                    type="submit"
                    disabled={loading || googleBusy}
                    className="btn-pill btn-gradient text-white w-full py-3.5 text-sm uppercase tracking-wider focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 disabled:opacity-60"
                  >
                    {loading || googleBusy ? (
                      t("auth.processing")
                    ) : (
                      <>
                        {t("auth.login.btn")} <ArrowRight aria-hidden="true" className="w-4 h-4" />
                      </>
                    )}
                  </button>
                </form>

                {googleEnabled && (
                  <button
                    type="button"
                    onClick={startGoogle}
                    disabled={loading || googleBusy}
                    className="btn-pill border border-border w-full mt-3 py-3.5 text-sm font-medium hover:bg-secondary focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 disabled:opacity-60"
                  >
                    {t("auth.google.button")}
                  </button>
                )}

                <div className="text-center mt-4">
                  <Link
                    to="/forgot-password"
                    className="inline-block text-sm text-primary link-underline pointer-coarse:py-2"
                  >
                    {t("auth.login.forgot")}
                  </Link>
                </div>
              </>
            )}
          </div>
        </div>
      </section>
    </Layout>
  );
};

export default function LoginPage() {
  const { user, accessToken } = useAppSelector((s) => s.auth);
  const [callback] = useState(readGoogleCallback);
  const [googleReturn] = useState(() => (callback ? readGoogleReturn() : undefined));
  const [existingSession] = useState(() => Boolean(user || accessToken || canRestoreSession()));
  useLayoutEffect(() => {
    if (!callback) return;
    // Remove the one-time authorization code before rendering the rest of the page.
    const url = new URL(window.location.href);
    for (const key of [
      "code",
      "state",
      "error",
      "error_description",
      "error_uri",
      "scope",
      "authuser",
      "prompt",
      "hd",
      "iss",
    ]) {
      url.searchParams.delete(key);
    }
    window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
    try {
      sessionStorage.removeItem(returnKey);
    } catch {
      // Storage may be unavailable.
    }
  }, [callback]);
  // Never replace a session that another tab restored during the provider redirect.
  if (callback && !existingSession)
    return <Login callback={callback} googleReturn={googleReturn} />;
  return (
    <SessionRestore>
      <Login />
    </SessionRestore>
  );
}
