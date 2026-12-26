import { useT } from '@watchpoint/i18n';
import { type FormEvent, useEffect, useState } from 'react';
import { Link } from 'react-router';
import { PortalError, result } from '../api.ts';
import { Button, Done, Field, Problem, useAction } from './forms.tsx';
import { Card } from './Frame.tsx';
import { useApi, useSessionChanged } from './session.tsx';

/** Asks for a link. The answer is the same for every address, so that nobody learns who has an account. */
export function Forgotten() {
  const t = useT();
  const api = useApi();
  const [email, setEmail] = useState('');
  const [sent, setSent] = useState(false);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      await result(api.client.POST('/api/v1/session/password/forgotten', { body: { email: email.trim() } }));
      setSent(true);
    });
  };
  return (
    <Card title={t('password.forgottenTitle')}>
      {sent ? (
        <Done>{t('password.sent')}</Done>
      ) : (
        <form className="flex flex-col gap-4" onSubmit={submit}>
          <p>{t('password.forgottenText')}</p>
          <Field
            label={t('signIn.email')}
            type="email"
            autoComplete="username"
            required
            value={email}
            onChange={(event) => setEmail(event.target.value)}
          />
          {error !== undefined && <Problem error={error} />}
          <Button type="submit" disabled={busy}>
            {t('password.send')}
          </Button>
        </form>
      )}
      <Link to="/" className="underline">
        {t('password.toSignIn')}
      </Link>
    </Card>
  );
}

const linkOf = (hash: string) => {
  const values = new URLSearchParams(hash.replace(/^#/, ''));
  const [userId, token] = [values.get('user'), values.get('token')];
  return userId !== null && token !== null ? { userId, token } : undefined;
};

/** The page of the link in an invitation or a reset. What is behind the # leaves the address at once and is not in the history. */
export function SetPassword() {
  const t = useT();
  const api = useApi();
  const sessionChanged = useSessionChanged();
  const [link, setLink] = useState(() => linkOf(window.location.hash));
  const [password, setPassword] = useState('');
  const [again, setAgain] = useState('');
  const [done, setDone] = useState(false);
  const { busy, error, run } = useAction();

  useEffect(() => {
    const take = () => {
      const next = linkOf(window.location.hash);
      if (next !== undefined) {
        setLink(next);
        setDone(false);
        window.history.replaceState(window.history.state, '', window.location.pathname);
      }
    };
    take();
    // Another link in the same window changes the address without loading the page.
    window.addEventListener('hashchange', take);
    return () => window.removeEventListener('hashchange', take);
  }, []);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      if (link === undefined) {
        throw new PortalError(400, 'portal.password.link_invalid');
      }
      if (password !== again) {
        throw new PortalError(400, 'page.passwordsDiffer');
      }
      await result(api.client.POST('/api/v1/session/password', { body: { ...link, password } }));
      setDone(true);
      // Every session of this person is over, also the one of this browser.
      await sessionChanged();
    });
  };

  return (
    <Card title={t('password.title')}>
      {done ? (
        <>
          <Done>{t('password.set')}</Done>
          <Link to="/" className="underline">
            {t('password.toSignIn')}
          </Link>
        </>
      ) : link === undefined ? (
        <>
          <Problem error={new PortalError(400, 'portal.password.link_invalid')} />
          <Link to="/forgotten" className="underline">
            {t('password.newLink')}
          </Link>
        </>
      ) : (
        <form className="flex flex-col gap-4" onSubmit={submit}>
          <Field
            label={t('password.new')}
            hint={t('password.rule')}
            type="password"
            autoComplete="new-password"
            minLength={12}
            required
            value={password}
            onChange={(event) => setPassword(event.target.value)}
          />
          <Field
            label={t('password.again')}
            type="password"
            autoComplete="new-password"
            required
            value={again}
            onChange={(event) => setAgain(event.target.value)}
          />
          {error !== undefined && <Problem error={error} />}
          <Button type="submit" disabled={busy}>
            {t('password.save')}
          </Button>
          <Link to="/forgotten" className="underline">
            {t('password.newLink')}
          </Link>
        </form>
      )}
    </Card>
  );
}
