import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { Link } from 'react-router';
import { type Session, result } from '../api.ts';
import { Button, Field, Problem, useAction } from './forms.tsx';
import { Card } from './Frame.tsx';
import { SecondFactorSetup } from './SecondFactorSetup.tsx';
import { useApi, useSessionChanged } from './session.tsx';

/** The sign-in of customers and partners, in the step in which it is (spec LPT §4.2). */
export function SignIn({ stage }: { stage: Session['stage'] }) {
  const t = useT();
  const sessionChanged = useSessionChanged();
  if (stage === 'secondFactor') {
    return (
      <Card key={stage} title={t('signIn.codeTitle')}>
        <CodeStep />
        <StartAgain />
      </Card>
    );
  }
  if (stage === 'secondFactorSetup') {
    return (
      <Card key={stage} title={t('secondFactor.title')}>
        <p>{t('secondFactor.needed')}</p>
        <SecondFactorSetup onDone={() => void sessionChanged()} />
        <StartAgain />
      </Card>
    );
  }
  return (
    <Card key={stage} title={t('signIn.title')}>
      <PasswordStep />
    </Card>
  );
}

function PasswordStep() {
  const t = useT();
  const api = useApi();
  const sessionChanged = useSessionChanged();
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      await result(api.client.POST('/api/v1/session', { body: { email: email.trim(), password } }));
      await sessionChanged();
    });
  };
  return (
    <form className="flex flex-col gap-4" onSubmit={submit}>
      <Field
        label={t('signIn.email')}
        type="email"
        autoComplete="username"
        required
        value={email}
        onChange={(event) => setEmail(event.target.value)}
      />
      <Field
        label={t('signIn.password')}
        type="password"
        autoComplete="current-password"
        required
        value={password}
        onChange={(event) => setPassword(event.target.value)}
      />
      {error !== undefined && <Problem error={error} />}
      <Button type="submit" disabled={busy}>
        {t('signIn.go')}
      </Button>
      <Link to="/forgotten" className="underline">
        {t('signIn.forgotten')}
      </Link>
    </form>
  );
}

function CodeStep() {
  const t = useT();
  const api = useApi();
  const sessionChanged = useSessionChanged();
  const [code, setCode] = useState('');
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      try {
        await result(api.client.POST('/api/v1/session/second-factor', { body: { code: code.trim() } }));
      } catch (refused) {
        setCode('');
        throw refused;
      }
      await sessionChanged();
    });
  };
  return (
    <form className="flex flex-col gap-4" onSubmit={submit}>
      <Field
        label={t('signIn.code')}
        hint={t('signIn.codeHint')}
        autoComplete="one-time-code"
        required
        value={code}
        onChange={(event) => setCode(event.target.value)}
      />
      {error !== undefined && <Problem error={error} />}
      <Button type="submit" disabled={busy}>
        {t('signIn.go')}
      </Button>
    </form>
  );
}

function StartAgain() {
  const t = useT();
  const api = useApi();
  const sessionChanged = useSessionChanged();
  const { busy, error, run } = useAction();
  return (
    <>
      {error !== undefined && <Problem error={error} />}
      <Button
        look="quiet"
        disabled={busy}
        onClick={() =>
          void run(async () => {
            await result(api.client.DELETE('/api/v1/session'));
            await sessionChanged();
          })
        }
      >
        {t('signIn.again')}
      </Button>
    </>
  );
}
