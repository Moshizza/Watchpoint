import { useT } from '@watchpoint/i18n';
import { QrCode } from '@watchpoint/ui';
import { type FormEvent, useState } from 'react';
import { type Schema, result } from '../api.ts';
import { Button, Field, Problem, useAction } from './forms.tsx';
import { useApi } from './session.tsx';

/** Turns the second factor on: the key for the app, a first code from it, then the recovery codes, which are shown this one time. */
export function SecondFactorSetup({ onDone }: { onDone: () => void }) {
  const t = useT();
  const api = useApi();
  const [setup, setSetup] = useState<Schema['SecondFactorSetup']>();
  const [codes, setCodes] = useState<readonly string[]>();
  const [code, setCode] = useState('');
  const { busy, error, run } = useAction();

  if (codes !== undefined) {
    return (
      <section className="flex flex-col gap-4" aria-label={t('secondFactor.codes')}>
        <p>{t('secondFactor.codesText')}</p>
        <ul className="grid grid-cols-1 gap-1 font-mono sm:grid-cols-2" dir="ltr">
          {codes.map((one) => (
            <li key={one}>{one}</li>
          ))}
        </ul>
        <Button onClick={onDone}>{t('secondFactor.kept')}</Button>
      </section>
    );
  }

  if (setup === undefined) {
    return (
      <>
        <p>{t('secondFactor.what')}</p>
        {error !== undefined && <Problem error={error} />}
        <Button
          disabled={busy}
          onClick={() =>
            void run(async () => setSetup(await result(api.client.POST('/api/v1/session/second-factor/setup'))))
          }
        >
          {t('secondFactor.start')}
        </Button>
      </>
    );
  }

  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      const answer = await result(
        api.client.POST('/api/v1/session/second-factor/confirm', { body: { code: code.trim() } }),
      );
      setCodes(answer.codes);
    });
  };
  return (
    <form className="flex flex-col gap-4" onSubmit={submit}>
      <p>{t('secondFactor.scan')}</p>
      <QrCode value={setup.uri} title={t('secondFactor.qr')} />
      <p>{t('secondFactor.enterKey')}</p>
      <p className="rounded-md border border-wp-border bg-wp-bg p-3 font-mono break-words" dir="ltr">
        {setup.secret.match(/.{1,4}/g)?.join(' ')}
      </p>
      <a href={setup.uri} className="underline">
        {t('secondFactor.open')}
      </a>
      <Field
        label={t('signIn.code')}
        inputMode="numeric"
        autoComplete="one-time-code"
        required
        value={code}
        onChange={(event) => setCode(event.target.value)}
      />
      {error !== undefined && <Problem error={error} />}
      <Button type="submit" disabled={busy}>
        {t('secondFactor.confirm')}
      </Button>
    </form>
  );
}
