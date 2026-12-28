import type { SignInResult } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { coverPage } from './covered.ts';
import { SignInStep, type PendingSignIn } from './SignInStep.tsx';
import { buttonClass, inputClass } from './styles.ts';
import { useSession } from './useSession.ts';

const activityEvents = ['pointerdown', 'keydown', 'wheel'] as const;

/**
 * Locks the screen after `idleLockMs` without input; unlocking asks for the password again (spec UIO §4.2). Nothing of the page is on the
 * screen meanwhile: no picture, no name.
 */
export function IdleLock(props: { locked: boolean; onLocked(locked: boolean): void }) {
  const { locked, onLocked: setLocked } = props;
  const t = useT('app');
  const { auth, idleLockMs } = useOperation();
  const session = useSession();
  const errorText = useErrorText();
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string>();
  const [step, setStep] = useState<PendingSignIn>();
  const [over, setOver] = useState(false);
  const timer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);

  const arm = useCallback(() => {
    clearTimeout(timer.current);
    if (idleLockMs !== undefined) {
      timer.current = setTimeout(() => {
        setLocked(true);
      }, idleLockMs);
    }
  }, [idleLockMs, setLocked]);

  useEffect(() => {
    if (locked) {
      clearTimeout(timer.current);
      return;
    }
    arm();
    const handler = () => {
      arm();
    };
    for (const name of activityEvents) {
      document.addEventListener(name, handler, { passive: true });
    }
    return () => {
      clearTimeout(timer.current);
      for (const name of activityEvents) {
        document.removeEventListener(name, handler);
      }
    };
  }, [arm, locked]);

  const cover = useMemo(() => document.createElement('div'), []);
  useLayoutEffect(() => {
    if (!locked) {
      return undefined;
    }
    document.body.append(cover);
    const uncover = coverPage(cover);
    cover.querySelector('input')?.focus();
    return () => {
      uncover();
      cover.remove();
    };
  }, [locked, cover]);

  const restart = useCallback(() => {
    setStep(undefined);
    setPassword('');
  }, []);
  const stepOver = useCallback(() => {
    restart();
    setOver(true);
  }, [restart]);

  if (!locked) {
    return null;
  }
  const login = (session?.user?.['login'] as string | undefined) ?? '';
  const done = (result: SignInResult) => {
    setPassword('');
    setError(undefined);
    if (result.status === 'signed') {
      setStep(undefined);
      setLocked(false);
    } else {
      setStep(result);
    }
  };
  const unlock = async (event: FormEvent) => {
    event.preventDefault();
    setOver(false);
    try {
      done(await auth.signIn(login, password));
    } catch (cause) {
      setError(errorText(cause).title);
    }
  };

  return createPortal(
    <div
      role="dialog"
      aria-modal="true"
      aria-label={t('lock.title')}
      className="pointer-events-auto fixed inset-0 z-50 flex items-center justify-center bg-wp-bg text-wp-text"
    >
      <div className="w-full max-w-sm space-y-3 rounded-lg border border-wp-border bg-wp-surface p-6">
        <h2 className="text-lg font-semibold">{t('lock.title')}</h2>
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
              void unlock(event);
            }}
          >
            <p className="text-sm">{t('lock.body', { login })}</p>
            <input
              className={inputClass}
              type="password"
              autoComplete="current-password"
              aria-label={t('signIn.password')}
              value={password}
              onChange={(event) => {
                setPassword(event.target.value);
              }}
            />
            {error && (
              <p role="alert" className="text-sm text-wp-state-alarm-fg">
                {error}
              </p>
            )}
            <button type="submit" className={buttonClass}>
              {t('lock.unlock')}
            </button>
          </form>
        )}
      </div>
    </div>,
    cover,
  );
}
