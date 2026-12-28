import { ApiError, type SignInResult } from '@watchpoint/api-client';
import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { Eye, EyeOff } from 'lucide-react';
import { type FormEvent, useCallback, useEffect, useEffectEvent, useRef, useState } from 'react';
import { useLocation, useNavigate, useSearchParams } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { idleStoreOf } from './idle.ts';
import { type ActiveMaintenance, MaintenanceMessage } from './MaintenanceMessage.tsx';
import { NetworkMessage, mayGoOn } from './NetworkMessage.tsx';
import { SignInStep, type PendingSignIn } from './SignInStep.tsx';
import { buttonClass, inputClass } from './styles.ts';

const cultures = ['en', 'fr', 'ar'] as const;
interface LocationState {
  from?: string;
  /** Whose page `from` was, when somebody was signed in. */
  of?: string;
  reason?: string;
}

/** Why the last session ended, where the page has a sentence for it. */
const closings = ['sessionRevoked', 'signedInElsewhere'];

/** What a provider's sign-in came back with. The address is anybody's to write: only the shape of a code is shown. */
function refusalOf(code: string): ApiError {
  return new ApiError({
    status: 401,
    code: /^identity\.[a-z_]+\.[a-z_]+$/.test(code) ? code : 'identity.oidc.provider_error',
    args: {},
    fieldErrors: [],
  });
}

/**
 * `/sign-in` (spec UIO §4.1): login and password, the external providers (web), language, the steps that may follow,
 * maintenance message. `returned`: the page a provider's sign-in comes back to.
 */
export function SignInPage(props: { returned?: boolean }) {
  const t = useT('app');
  const { culture, setCulture } = useCulture();
  const { auth, platform } = useOperation();
  const navigate = useNavigate();
  const state = (useLocation().state ?? {}) as LocationState;
  const errorText = useErrorText();
  const site = useSiteInfo();
  const [login, setLogin] = useState('');
  const [password, setPassword] = useState('');
  const [reveal, setReveal] = useState(false);
  const { returned = false } = props;
  const [search] = useSearchParams();
  const exchangeCode = returned ? search.get('exchangeCode') : null;
  const [busy, setBusy] = useState(exchangeCode !== null);
  const [error, setError] = useState<unknown>(() =>
    returned && exchangeCode === null ? refusalOf(search.get('error') ?? '') : undefined,
  );
  const [step, setStep] = useState<PendingSignIn>();

  const [over, setOver] = useState(false);
  // Loaded again later, with the reason still in the browser's history: without a session the form is the way back.
  const [kept] = useState(() => auth.session !== undefined || mayGoOn(auth.refreshError));
  const external = platform.externalSignIn;
  const providers = useApiQuery<{ id: string; name: string }[]>('/api/v1/auth/oidc/providers', undefined, {
    enabled: external !== undefined,
  });
  // The node refuses a password here; until it has answered, the form is not offered either.
  const ssoOnly = platform.kind === 'web' && site.data?.webSsoOnly === true;
  const asked = platform.kind !== 'web' || !site.isPending;

  /** Back to the form: the password is asked again. */
  const restart = useCallback(() => {
    setStep(undefined);
    setPassword('');
  }, []);
  const stepOver = useCallback(() => {
    restart();
    setOver(true);
  }, [restart]);

  const done = (result: SignInResult) => {
    if (result.status !== 'signed') {
      setStep(result);
      return;
    }
    const userId = result.session.user?.id ?? 'anonymous';
    const asked = state.of === undefined || state.of === userId ? state.from : undefined;
    const from = asked ?? (returned ? external?.from() : undefined);
    const last = platform.storage.get(`wp.${userId}.lastRoute`);
    // Who has just given the password is here: a lock of an earlier session of theirs is over.
    void idleStoreOf(platform)
      .open(userId, Date.now())
      .catch(() => undefined);
    void navigate(from ?? (last ? (JSON.parse(last) as string) : '/explore'), { replace: true });
  };

  // Once, also when React runs the effect twice: the code works a single time.
  const exchanged = useRef(false);
  const signedIn = useEffectEvent(done);
  useEffect(() => {
    if (exchangeCode === null || exchanged.current) {
      return;
    }
    exchanged.current = true;
    auth
      .exchangeExternal(exchangeCode)
      .then((result) => {
        signedIn(result);
      }, setError)
      .finally(() => {
        setBusy(false);
      });
  }, [exchangeCode, auth]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError(undefined);
    setOver(false);
    try {
      done(await auth.signIn(login, password));
    } catch (cause) {
      setError(cause);
    } finally {
      setBusy(false);
    }
  };

  // Nobody may be at the workstation when the maintenance ends: the form comes back without the password.
  const { from, of } = state;
  const toForm = useCallback(() => {
    setError(undefined);
    setPassword('');
    void navigate('/sign-in', { replace: true, state: { from, of } });
  }, [navigate, from, of]);

  const changeLanguage = (next: string) => {
    platform.storage.set('wp.language', next);
    void setCulture(next);
  };

  const refused = error instanceof ApiError && error.code === 'maintenance.active' ? error : undefined;
  if (refused !== undefined || state.reason === 'maintenance') {
    return (
      <MaintenanceMessage known={refused?.args as ActiveMaintenance | undefined} onOver={toForm} onSignIn={toForm} />
    );
  }

  if (state.reason === 'networkNotAllowed' && kept) {
    return (
      <NetworkMessage
        onBack={() => {
          void navigate(from ?? '/explore', { replace: true });
        }}
        onOver={toForm}
      />
    );
  }

  const text = error === undefined ? undefined : errorText(error);
  return (
    <main className="flex min-h-screen items-center justify-center bg-wp-bg p-4 text-wp-text">
      <div className="w-full max-w-sm space-y-4 rounded-lg border border-wp-border bg-wp-surface p-6">
        <header className="space-y-1">
          <p data-testid="site-name" className="text-sm text-wp-text-muted">
            {site.data?.siteName ?? platform.serverProfile().siteName ?? ''}
          </p>
          <h1 className="text-xl font-semibold">{t('signIn.title')}</h1>
        </header>

        <label className="block space-y-1 text-sm">
          <span>{t('signIn.language')}</span>
          <select
            className={inputClass}
            value={cultures.includes(culture as (typeof cultures)[number]) ? culture : 'en'}
            onChange={(event) => {
              changeLanguage(event.target.value);
            }}
          >
            {cultures.map((c) => (
              <option key={c} value={c}>
                {t(`language.${c}`)}
              </option>
            ))}
          </select>
        </label>

        {state.reason !== undefined && closings.includes(state.reason) && (
          <p role="status" className="rounded-md bg-wp-state-warning-bg p-2 text-sm text-wp-state-warning-fg">
            {t(`signIn.${state.reason}`)}
          </p>
        )}

        {over && (
          <p role="status" className="rounded-md bg-wp-state-warning-bg p-2 text-sm text-wp-state-warning-fg">
            {t('signIn.secondFactor.over')}
          </p>
        )}

        {step ? (
          <SignInStep step={step} onDone={done} onOver={stepOver} onCancel={restart} />
        ) : (
          <>
            {ssoOnly || !asked ? null : (
              <form
                className="space-y-3"
                onSubmit={(event) => {
                  void submit(event);
                }}
              >
                <label className="block space-y-1 text-sm">
                  <span>{t('signIn.login')}</span>
                  <input
                    className={inputClass}
                    value={login}
                    autoComplete="username"
                    required
                    onChange={(event) => {
                      setLogin(event.target.value);
                    }}
                  />
                </label>
                <div className="space-y-1 text-sm">
                  <label htmlFor="signin-password">{t('signIn.password')}</label>
                  <div className="flex gap-2">
                    <input
                      id="signin-password"
                      className={inputClass}
                      type={reveal ? 'text' : 'password'}
                      value={password}
                      autoComplete="current-password"
                      required
                      onChange={(event) => {
                        setPassword(event.target.value);
                      }}
                    />
                    <button
                      type="button"
                      aria-label={t(reveal ? 'signIn.hidePassword' : 'signIn.showPassword')}
                      className="rounded-md border border-wp-border px-2"
                      onClick={() => {
                        setReveal(!reveal);
                      }}
                    >
                      {reveal ? (
                        <EyeOff className="h-4 w-4" aria-hidden="true" />
                      ) : (
                        <Eye className="h-4 w-4" aria-hidden="true" />
                      )}
                    </button>
                  </div>
                </div>
                <button type="submit" className={buttonClass} disabled={busy}>
                  {t('signIn.submit')}
                </button>
              </form>
            )}
            {text && (
              <p role="alert" className="text-sm text-wp-state-alarm-fg">
                {text.title}
              </p>
            )}
            {(external === undefined ? [] : (providers.data ?? [])).map((provider) => (
              <button
                key={provider.id}
                type="button"
                className={buttonClass}
                disabled={busy}
                onClick={() => external?.start(provider.id, of === undefined ? from : undefined)}
              >
                {t('signIn.external', { name: provider.name })}
              </button>
            ))}
            {ssoOnly && providers.data?.length === 0 ? <p role="status">{t('signIn.noProvider')}</p> : null}
          </>
        )}
      </div>
    </main>
  );
}
