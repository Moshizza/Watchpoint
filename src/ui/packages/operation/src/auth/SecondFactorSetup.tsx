import { ApiError, type SignInResult, type TotpEnrolment } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { QRCodeSVG } from 'qrcode.react';
import { type FormEvent, useCallback, useEffect, useRef, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { buttonClass, inputClass, linkClass, secondaryButtonClass } from './styles.ts';

/**
 * The first set-up of the second factor, when the site asks for one and the user has none (spec UIO §4.1, IDN §10): the
 * QR code, a first code of the application, then the recovery codes. They are given once: the page goes on only when the
 * user says that they are kept. The session exists from the first code on.
 */
export function SecondFactorSetup(props: {
  enrolmentToken: string;
  onDone(result: SignInResult): void;
  /** The step is over: the sign-in starts again. */
  onOver(): void;
  onCancel(): void;
}) {
  const t = useT('app');
  const { auth } = useOperation();
  const errorText = useErrorText();
  const [enrolment, setEnrolment] = useState<TotpEnrolment>();
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [kept, setKept] = useState<{ result: SignInResult; recoveryCodes: readonly string[] }>();

  const { enrolmentToken, onOver } = props;
  const failed = useCallback(
    (cause: unknown) => {
      if (cause instanceof ApiError && cause.code === 'identity.token.invalid') {
        onOver();
        return;
      }
      const text = errorText(cause);
      setError(text.fields[0]?.message ?? text.title);
    },
    [errorText, onOver],
  );

  // Each begin replaces the secret of the one before: once for a token, also when React runs the effect twice.
  const begun = useRef<string>(undefined);
  const begin = useCallback(() => {
    begun.current = enrolmentToken;
    setError(undefined);
    auth.beginMfaEnrolment(enrolmentToken).then(setEnrolment, failed);
  }, [auth, enrolmentToken, failed]);
  useEffect(() => {
    if (begun.current !== enrolmentToken) {
      begin();
    }
  }, [begin, enrolmentToken]);

  // Where the user goes on: at the code as soon as there is something to scan, also after a wrong one.
  const field = useRef<HTMLInputElement>(null);
  useEffect(() => {
    field.current?.focus();
  }, [enrolment, error]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    setError(undefined);
    try {
      setKept(await auth.completeMfaEnrolment(enrolmentToken, code.replace(/\s/g, '')));
    } catch (cause) {
      setCode('');
      failed(cause);
    } finally {
      setBusy(false);
    }
  };

  if (kept !== undefined) {
    return (
      <RecoveryCodes
        codes={kept.recoveryCodes}
        onContinue={() => {
          props.onDone(kept.result);
        }}
      />
    );
  }

  return (
    <form
      className="space-y-3"
      data-testid="second-factor-setup"
      onSubmit={(event) => {
        void submit(event);
      }}
    >
      <h2 className="font-semibold">{t('signIn.setup.title')}</h2>
      <p className="text-sm">{t('signIn.setup.why')}</p>
      {enrolment && (
        <>
          <p className="text-sm">{t('signIn.setup.scan')}</p>
          <QRCodeSVG
            value={enrolment.otpAuthUri}
            size={192}
            marginSize={4}
            title={t('signIn.setup.qr')}
            data-testid="second-factor-qr"
            className="mx-auto rounded-md"
          />
          <div className="space-y-1 text-sm">
            <p id="second-factor-key">{t('signIn.setup.key')}</p>
            <code dir="ltr" aria-labelledby="second-factor-key" className="block break-words font-mono select-all">
              {enrolment.secret.match(/.{1,4}/g)?.join(' ')}
            </code>
          </div>
          <label className="block space-y-1 text-sm">
            <span className="block">{t('signIn.setup.code')}</span>
            <input
              ref={field}
              className={`${inputClass} font-mono tracking-widest`}
              dir="ltr"
              value={code}
              required
              inputMode="numeric"
              autoComplete="one-time-code"
              onChange={(event) => {
                setCode(event.target.value);
              }}
            />
          </label>
        </>
      )}
      {error && (
        <p role="alert" className="text-sm text-wp-state-alarm-fg">
          {error}
        </p>
      )}
      {enrolment ? (
        <button type="submit" className={buttonClass} disabled={busy || code.trim() === ''}>
          {t('signIn.setup.confirm')}
        </button>
      ) : error ? (
        <button type="button" className={buttonClass} onClick={begin}>
          {t('signIn.setup.retry')}
        </button>
      ) : null}
      <div>
        <button type="button" className={linkClass} onClick={props.onCancel}>
          {t('signIn.secondFactor.back')}
        </button>
      </div>
    </form>
  );
}

function RecoveryCodes(props: { codes: readonly string[]; onContinue(): void }) {
  const t = useT('app');
  const { platform } = useOperation();
  const site = useSiteInfo();
  const [stored, setStored] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);

  const save = () => {
    const name = site.data?.siteName ?? platform.serverProfile().siteName ?? '';
    const text = [t('signIn.recovery.file', { site: name }), '', ...props.codes, ''].join('\r\n');
    const url = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }));
    const link = document.createElement('a');
    link.href = url;
    link.download = 'watchpoint-recovery-codes.txt';
    link.click();
    URL.revokeObjectURL(url);
  };

  return (
    <div className="space-y-3" data-testid="recovery-codes">
      <h2 ref={heading} tabIndex={-1} className="font-semibold focus:outline-none">
        {t('signIn.recovery.title')}
      </h2>
      <p className="text-sm">{t('signIn.recovery.why')}</p>
      <ul dir="ltr" className="grid grid-cols-2 gap-1 rounded-md bg-wp-bg p-3 text-center font-mono text-sm">
        {props.codes.map((code) => (
          <li key={code}>{code}</li>
        ))}
      </ul>
      <button type="button" className={secondaryButtonClass} onClick={save}>
        {t('signIn.recovery.save')}
      </button>
      <label className="flex items-start gap-2 text-sm">
        <input
          type="checkbox"
          className="mt-1"
          checked={stored}
          onChange={(event) => {
            setStored(event.target.checked);
          }}
        />
        <span>{t('signIn.recovery.kept')}</span>
      </label>
      <button type="button" className={buttonClass} disabled={!stored} onClick={props.onContinue}>
        {t('signIn.recovery.continue')}
      </button>
    </div>
  );
}
