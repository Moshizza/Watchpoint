import { Button, cn, Field, Message, PasswordInput, TextInput } from '@watchpoint/ui';
import { loneCard } from './LonePage.tsx';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useEffect, useLayoutEffect, useMemo, useState } from 'react';
import { createPortal } from 'react-dom';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { coverPage } from './covered.ts';
import { useSession } from './useSession.ts';

/**
 * What is on the screen instead of the page while it is locked (spec UIO §4.2): nothing of the page, no picture, no name. `asleep`: an
 * empty screen, because the computer goes to sleep.
 */
export function IdleLock(props: { view: 'locked' | 'asleep'; onUnlocked(): void }) {
  const { view } = props;
  const cover = useMemo(() => document.createElement('div'), []);
  useLayoutEffect(() => {
    document.body.append(cover);
    const uncover = coverPage(cover);
    return () => {
      uncover();
      cover.remove();
    };
  }, [cover]);
  return createPortal(
    <div className="pointer-events-auto fixed inset-0 z-50 flex items-center justify-center bg-wp-bg p-4 text-wp-text">
      {view === 'locked' && <Unlock onUnlocked={props.onUnlocked} cover={cover} />}
    </div>,
    cover,
  );
}

function Unlock(props: { cover: HTMLElement; onUnlocked(): void }) {
  const { cover } = props;
  const t = useT('app');
  const { auth } = useOperation();
  const session = useSession();
  const errorText = useErrorText();
  const [password, setPassword] = useState('');
  const [code, setCode] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const login = (session?.user?.['login'] as string | undefined) ?? '';
  const hasPassword = session?.idleLock?.password !== false;
  const asksCode = code !== undefined;

  useEffect(() => {
    cover.querySelector<HTMLElement>(asksCode ? 'input[inputmode=numeric]' : 'input, button')?.focus();
  }, [cover, asksCode]);

  const unlock = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError(undefined);
    try {
      if ((await auth.unlock(password, code?.replace(/\s/g, ''))) === 'unlocked') {
        props.onUnlocked();
        return;
      }
      setCode('');
    } catch (cause) {
      // Whatever went wrong, also a node that does not answer: the screen stays locked and says why.
      const wrong = cause instanceof ApiError && cause.code === 'identity.stepup.invalid';
      setError(!wrong ? errorText(cause).title : asksCode ? t('signIn.secondFactor.totp.wrong') : t('lock.wrong'));
      if (asksCode && wrong) {
        setCode('');
      }
    }
    setBusy(false);
  };
  // The guard leads to the sign-in page, which gives the same person this page back.
  const signOut = () => {
    void auth.signOut().catch(() => undefined);
  };

  return (
    <div role="dialog" aria-modal="true" aria-label={t('lock.title')} className={cn(loneCard, 'flex flex-col gap-4')}>
      <h2 className="text-xl font-bold">{t('lock.title')}</h2>
      {hasPassword ? (
        <form
          className="flex flex-col gap-4"
          onSubmit={(event) => {
            void unlock(event);
          }}
        >
          <p className="text-sm">{t('lock.body', { login })}</p>
          <PasswordInput
            autoComplete="current-password"
            aria-label={t('signIn.password')}
            value={password}
            onChange={(event) => {
              setPassword(event.target.value);
            }}
          />
          {asksCode && (
            <Field label={t('signIn.secondFactor.totp.label')}>
              <TextInput
                inputMode="numeric"
                autoComplete="one-time-code"
                value={code}
                onChange={(event) => {
                  setCode(event.target.value);
                }}
              />
            </Field>
          )}
          {error && <Message tone="error">{error}</Message>}
          <Button type="submit" variant="primary" disabled={busy}>
            {t('lock.unlock')}
          </Button>
        </form>
      ) : (
        <p className="text-sm">{t('lock.noPassword', { login })}</p>
      )}
      <Button variant="quiet" size="sm" onClick={signOut}>
        {t('userMenu.signOut')}
      </Button>
    </div>
  );
}
