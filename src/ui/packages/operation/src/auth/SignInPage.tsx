import { ApiError, type SignInResult } from '@watchpoint/api-client';
import { useCulture, useT } from '@watchpoint/i18n';
import { Eye, EyeOff } from 'lucide-react';
import { type FormEvent, useCallback, useState } from 'react';
import { useLocation, useNavigate } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { idleStoreOf } from './idle.ts';
import { type ActiveMaintenance, MaintenanceMessage } from './MaintenanceMessage.tsx';
import { SignInStep, type PendingSignIn } from './SignInStep.tsx';
import { buttonClass, inputClass } from './styles.ts';

const cultures = ['en', 'fr', 'ar'] as const;
interface LocationState {
  from?: string;
  reason?: string;
}

/** `/sign-in` (spec UIO §4.1): login and password, language, the steps that may follow, maintenance message. */
export function SignInPage() {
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
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>();
  const [step, setStep] = useState<PendingSignIn>();

  const [over, setOver] = useState(false);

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
    const last = platform.storage.get(`wp.${userId}.lastRoute`);
    // Who has just given the password is here: a lock of an earlier session of theirs is over.
    void idleStoreOf(platform)
      .open(userId, Date.now())
      .catch(() => undefined);
    void navigate(state.from ?? (last ? (JSON.parse(last) as string) : '/explore'), { replace: true });
  };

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
  const { from } = state;
  const toForm = useCallback(() => {
    setError(undefined);
    setPassword('');
    void navigate('/sign-in', { replace: true, state: { from } });
  }, [navigate, from]);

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

        {state.reason === 'sessionRevoked' && (
          <p role="status" className="rounded-md bg-wp-state-warning-bg p-2 text-sm text-wp-state-warning-fg">
            {t('signIn.sessionRevoked')}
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
            {text && (
              <p role="alert" className="text-sm text-wp-state-alarm-fg">
                {text.title}
              </p>
            )}
            <button type="submit" className={buttonClass} disabled={busy}>
              {t('signIn.submit')}
            </button>
          </form>
        )}
      </div>
    </main>
  );
}
