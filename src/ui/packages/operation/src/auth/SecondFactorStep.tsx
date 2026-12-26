import { ApiError, type SignInResult } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useEffect, useRef, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { buttonClass, inputClass, linkClass } from './styles.ts';

/** How long the server waits for the second factor, and how many wrong codes it takes (IDN §10). */
export const secondFactorMs = 5 * 60_000;
const maxFailures = 5;

type Method = 'totp' | 'recovery';

/**
 * The code of the authenticator application after the password, or one of the recovery codes (spec UIO §4.1). The server
 * does not say whether a code is wrong or the step is over, so the page keeps count.
 */
export function SecondFactorStep(props: {
  mfaToken: string;
  methods: readonly string[];
  onDone(result: SignInResult): void;
  /** The step is over (time or wrong codes): the sign-in starts again. */
  onOver(): void;
  onCancel(): void;
}) {
  const t = useT('app');
  const { auth } = useOperation();
  const errorText = useErrorText();
  const offered = (['totp', 'recovery'] as const).filter((method) => props.methods.includes(method));
  const [method, setMethod] = useState<Method | undefined>(offered[0]);
  const [code, setCode] = useState('');
  const [failures, setFailures] = useState(0);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();

  const { onOver } = props;
  useEffect(() => {
    const timer = setTimeout(onOver, secondFactorMs);
    return () => {
      clearTimeout(timer);
    };
  }, [onOver]);

  const field = useRef<HTMLInputElement>(null);
  useEffect(() => {
    field.current?.focus();
  }, [method, error]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (method === undefined) {
      return;
    }
    setBusy(true);
    setError(undefined);
    try {
      props.onDone(await auth.verifyMfa(props.mfaToken, method, code.replace(/\s/g, '')));
    } catch (cause) {
      setBusy(false);
      setCode('');
      if (!(cause instanceof ApiError) || cause.code !== 'identity.signin.mfa_invalid') {
        setError(errorText(cause).title);
      } else if (failures + 1 >= maxFailures) {
        onOver();
      } else {
        setFailures(failures + 1);
        setError(t(`signIn.secondFactor.${method}.wrong`));
      }
    }
  };

  if (method === undefined) {
    return (
      <>
        <p role="alert">{t('signIn.mfaUnavailable')}</p>
        <button type="button" className={linkClass} onClick={props.onCancel}>
          {t('signIn.secondFactor.back')}
        </button>
      </>
    );
  }
  const other = offered.find((candidate) => candidate !== method);
  return (
    <form
      className="space-y-3"
      data-testid="second-factor"
      onSubmit={(event) => {
        void submit(event);
      }}
    >
      <h2 className="font-semibold">{t('signIn.secondFactor.title')}</h2>
      <label className="block space-y-1 text-sm">
        <span className="block">{t(`signIn.secondFactor.${method}.label`)}</span>
        <input
          key={method}
          ref={field}
          className={`${inputClass} font-mono tracking-widest`}
          dir="ltr"
          value={code}
          required
          inputMode={method === 'totp' ? 'numeric' : 'text'}
          autoComplete={method === 'totp' ? 'one-time-code' : 'off'}
          spellCheck={false}
          aria-describedby="second-factor-hint"
          onChange={(event) => {
            setCode(event.target.value);
          }}
        />
      </label>
      <p id="second-factor-hint" className="text-sm text-wp-text-muted">
        {t(`signIn.secondFactor.${method}.hint`)}
      </p>
      {error && (
        <p role="alert" className="text-sm text-wp-state-alarm-fg">
          {error}
        </p>
      )}
      <button type="submit" className={buttonClass} disabled={busy || code.trim() === ''}>
        {t('signIn.submit')}
      </button>
      <div className="flex flex-wrap gap-x-4 gap-y-1">
        {other && (
          <button
            type="button"
            className={linkClass}
            onClick={() => {
              setMethod(other);
              setCode('');
              setError(undefined);
            }}
          >
            {t(`signIn.secondFactor.${other}.use`)}
          </button>
        )}
        <button type="button" className={linkClass} onClick={props.onCancel}>
          {t('signIn.secondFactor.back')}
        </button>
      </div>
    </form>
  );
}
