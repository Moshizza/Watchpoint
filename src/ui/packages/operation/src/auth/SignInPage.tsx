import { Button, Field, Message, PasswordInput, Select, TextInput } from '@watchpoint/ui';
import { LonePage } from './LonePage.tsx';
import { ApiError, type SignInResult } from '@watchpoint/api-client';
import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { type FormEvent, useCallback, useEffect, useEffectEvent, useRef, useState } from 'react';
import { useLocation, useNavigate, useSearchParams } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { idleStoreOf } from './idle.ts';
import { type ActiveMaintenance, MaintenanceMessage } from './MaintenanceMessage.tsx';
import { NetworkMessage, mayGoOn } from './NetworkMessage.tsx';
import { SignInStep, type PendingSignIn } from './SignInStep.tsx';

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
    <LonePage>
      <header className="flex flex-col gap-1">
        <p data-testid="site-name" className="text-sm text-wp-text-muted">
          {site.data?.siteName ?? platform.serverProfile().siteName ?? ''}
        </p>
        <h1 className="text-2xl font-bold">{t('signIn.title')}</h1>
      </header>

      {state.reason !== undefined && closings.includes(state.reason) && (
        <Message tone="warning">{t(`signIn.${state.reason}`)}</Message>
      )}

      {over && <Message tone="warning">{t('signIn.secondFactor.over')}</Message>}

      {step ? (
        <SignInStep step={step} onDone={done} onOver={stepOver} onCancel={restart} />
      ) : (
        <>
          {ssoOnly || !asked ? null : (
            <form
              className="flex flex-col gap-4"
              onSubmit={(event) => {
                void submit(event);
              }}
            >
              <Field label={t('signIn.login')}>
                <TextInput
                  value={login}
                  autoComplete="username"
                  required
                  onChange={(event) => {
                    setLogin(event.target.value);
                  }}
                />
              </Field>
              <Field label={t('signIn.password')}>
                <PasswordInput
                  value={password}
                  autoComplete="current-password"
                  required
                  onChange={(event) => {
                    setPassword(event.target.value);
                  }}
                />
              </Field>
              <Button type="submit" variant="primary" disabled={busy}>
                {t('signIn.submit')}
              </Button>
            </form>
          )}
          {text && <Message tone="error">{text.title}</Message>}
          {(external === undefined ? [] : (providers.data ?? [])).map((provider) => (
            <Button
              key={provider.id}
              disabled={busy}
              onClick={() => external?.start(provider.id, of === undefined ? from : undefined)}
            >
              {t('signIn.external', { name: provider.name })}
            </Button>
          ))}
          {ssoOnly && providers.data?.length === 0 ? <p role="status">{t('signIn.noProvider')}</p> : null}
        </>
      )}
      <div className="border-t border-wp-border pt-4">
        <Field label={t('signIn.language')}>
          <Select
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
          </Select>
        </Field>
      </div>
    </LonePage>
  );
}
