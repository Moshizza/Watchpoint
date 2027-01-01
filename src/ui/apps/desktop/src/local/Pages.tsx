import { Badge, Button, Card, Field, Message, PasswordInput, TextInput } from '@watchpoint/ui';
import { useEffect, useState, type FormEvent, type ReactNode } from 'react';
import type {
  DiscoveredSite,
  AboutInfo,
  KioskExitResult,
  WorkstationView,
  OfflineView,
  ProbeErrorCode,
  ProfileView,
  ShellPagesApi,
  TrustPageModel,
} from '../shared/shell.ts';
import type { Translate } from './texts.ts';

export interface PageProps {
  api: ShellPagesApi;
  t: Translate;
  /** Moves to another local page (default: `location.assign`). */
  navigate?: (page: string) => void;
  /** Asks the user to confirm (default: `window.confirm`). */
  confirm?: (message: string) => boolean;
}

/** `url` without the slashes at its end. */
function withoutTrailingSlashes(url: string): string {
  let end = url.length;
  while (url[end - 1] === '/') {
    end -= 1;
  }
  return url.slice(0, end);
}

const go = (props: PageProps, page: string) => {
  (props.navigate ?? ((target: string) => window.location.assign(target)))(page);
};

function Layout(props: { title: string; children: ReactNode }) {
  return (
    <main className="mx-auto flex w-full max-w-3xl flex-col gap-3 p-5 text-sm sm:gap-4 sm:px-6 sm:py-10">
      <h1 className="text-2xl font-semibold">{props.title}</h1>
      {props.children}
    </main>
  );
}

/** An address, a fingerprint, a version: read from left to right in every language, and broken where the line ends. */
function Exact(props: { children: ReactNode; className?: string }) {
  return (
    <bdi dir="ltr" className={`wrap-anywhere ${props.className ?? ''}`}>
      {props.children}
    </bdi>
  );
}

const fingerprint = 'block font-mono text-lg tracking-wide';
const list = 'flex flex-col gap-2';
const row = 'flex flex-wrap items-center justify-between gap-3 rounded border border-wp-border p-3';

const errorKeys: Record<ProbeErrorCode, Parameters<Translate>[0]> = {
  invalidUrl: 'errorInvalidUrl',
  unreachable: 'errorUnreachable',
  notANode: 'errorNotANode',
  invalidCa: 'errorInvalidCa',
  caMismatch: 'errorCaMismatch',
};

/** profiles.html: the site list and "add a site" (spec DSK §4.2 step 2). */
export function ProfilesPage(props: PageProps) {
  const { api, t } = props;
  const [profiles, setProfiles] = useState<ProfileView[] | undefined>(undefined);
  const [url, setUrl] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<ProbeErrorCode | undefined>(undefined);
  const [found, setFound] = useState<DiscoveredSite[] | undefined>(undefined);
  const refresh = () => void api.profiles().then(setProfiles);
  useEffect(refresh, [api]);
  // Spec DSK §10: the nodes advertised on this network, listened for 3 s when the page opens.
  useEffect(() => {
    let current = true;
    api.discover().then(
      (sites) => current && setFound(sites),
      () => current && setFound([]),
    );
    return () => {
      current = false;
    };
  }, [api]);

  const probe = async (target: string) => {
    setBusy(true);
    setError(undefined);
    const outcome = await api.probe(target.trim());
    setBusy(false);
    if (outcome.kind === 'error') {
      setError(outcome.code);
    }
  };
  const add = async (event: FormEvent) => {
    event.preventDefault();
    await probe(url);
  };
  const known = new Set(profiles?.flatMap((profile) => profile.urls.map(withoutTrailingSlashes)) ?? []);
  const discovered = found?.filter((site) => !known.has(site.url));
  const remove = async (profile: ProfileView) => {
    if ((props.confirm ?? ((message: string) => window.confirm(message)))(t('removeConfirm', { name: profile.name }))) {
      await api.remove(profile.id);
      refresh();
    }
  };

  return (
    <Layout title={t('sitesTitle')}>
      <p>{t('sitesIntro')}</p>
      {profiles?.length === 0 && <p className="text-wp-text-muted">{t('noSites')}</p>}
      <ul className={list}>
        {profiles?.map((profile) => (
          <li key={profile.id} className={`${row} bg-wp-surface shadow`}>
            <div className="flex min-w-0 flex-1 flex-col gap-1">
              <div className="flex flex-wrap items-center gap-2">
                <strong className="text-base">{profile.name}</strong>
                {profile.active && <Badge>{t('active')}</Badge>}
                {profile.readOnly && <Badge>{t('managed')}</Badge>}
              </div>
              <div className="text-wp-text-muted">
                <Exact>{profile.urls.join(', ')}</Exact>
              </div>
              <div className="text-wp-text-muted">
                {profile.trustMode === 'pinnedCa'
                  ? t('trustPinned', { fingerprint: profile.formattedFingerprint ?? '' })
                  : t('trustSystem')}
              </div>
            </div>
            <div className="flex flex-wrap gap-2">
              <Button variant="primary" onClick={() => void api.connect(profile.id)}>
                {t('connect')}
              </Button>
              {!profile.readOnly && <Button onClick={() => void remove(profile)}>{t('remove')}</Button>}
            </div>
          </li>
        ))}
      </ul>
      <div aria-busy={found === undefined}>
        <Card title={t('sitesFound')}>
          {found === undefined && <p className="text-wp-text-muted">{t('searching')}</p>}
          {discovered?.length === 0 && <p className="text-wp-text-muted">{t('noSitesFound')}</p>}
          <ul className={list}>
            {discovered?.map((site) => (
              <li key={site.url} className={row} data-testid="found-site">
                <div className="flex min-w-0 flex-1 flex-col gap-1">
                  <strong>{site.site ?? site.name}</strong>
                  {site.node !== undefined && (
                    <div className="text-wp-text-muted">{t('foundNode', { node: site.node })}</div>
                  )}
                  <div className="text-wp-text-muted">
                    <Exact>{site.url}</Exact>
                  </div>
                </div>
                <div className="flex flex-wrap gap-2">
                  <Button
                    disabled={busy}
                    onClick={() => {
                      setUrl(site.url);
                      void probe(site.url);
                    }}
                  >
                    {t('use')}
                  </Button>
                </div>
              </li>
            ))}
          </ul>
        </Card>
      </div>
      <Card title={t('addSite')}>
        <form className="flex flex-col items-start gap-3" onSubmit={(event) => void add(event)}>
          <Field label={t('siteUrl')} className="w-full">
            <TextInput
              dir="ltr"
              type="url"
              required
              value={url}
              placeholder={t('siteUrlHint')}
              onChange={(event) => setUrl(event.target.value)}
            />
          </Field>
          <Button type="submit" disabled={busy}>
            {busy ? t('adding') : t('add')}
          </Button>
          {error !== undefined && (
            <Message tone="error" className="w-full">
              {t(errorKeys[error])}
            </Message>
          )}
        </form>
      </Card>
    </Layout>
  );
}

/**
 * trust.html (spec DSK §4.3): a first-time prompt to compare fingerprints out of band, or the blocking
 * "certificate changed" page, which offers no way to continue (DSK-U-005).
 */
export function TrustPage(props: PageProps) {
  const { api, t } = props;
  const [model, setModel] = useState<TrustPageModel | undefined | null>(null);
  const [name, setName] = useState('');
  const [expired, setExpired] = useState(false);
  useEffect(() => {
    void api.trustModel().then((value) => {
      setModel(value);
      if (value?.kind === 'prompt') {
        setName(value.siteName ?? new URL(value.url).hostname);
      }
    });
  }, [api]);

  if (model === null) {
    return null;
  }
  const back = (
    <Button className="self-start" onClick={() => go(props, 'profiles.html')}>
      {t('backToSites')}
    </Button>
  );
  if (model === undefined || expired) {
    return (
      <Layout title={t('trustTitle')}>
        <p>{expired ? t('trustExpired') : t('noPending')}</p>
        {back}
      </Layout>
    );
  }
  if (model.kind === 'changed') {
    return (
      <Layout title={t('changedTitle')}>
        <Message tone="error">
          <p>{t('changedIntro', { name: model.profileName })}</p>
          <dl className="[&>dd]:mb-2 [&>dt]:font-semibold">
            <dt>{t('changedExpected')}</dt>
            <dd>
              <Exact className={fingerprint}>{model.expected}</Exact>
            </dd>
            <dt>{t('changedPresented')}</dt>
            <dd>
              {model.presented === undefined ? (
                t('changedNone')
              ) : (
                <Exact className={fingerprint}>{model.presented}</Exact>
              )}
            </dd>
          </dl>
          <p>{t('changedAdvice')}</p>
        </Message>
        {back}
      </Layout>
    );
  }
  const accept = async (event: FormEvent) => {
    event.preventDefault();
    const result = await api.acceptTrust(model.promptId, name.trim() || model.url);
    if (!result.ok) {
      setExpired(true);
    }
  };
  const reject = async () => {
    await api.rejectTrust(model.promptId);
    go(props, 'profiles.html');
  };
  return (
    <Layout title={t('trustTitle')}>
      <p>{t('trustIntro', { url: model.url })}</p>
      <Card title={t('fingerprint')}>
        <p data-testid="fingerprint">
          <Exact className={fingerprint}>{model.formattedFingerprint}</Exact>
        </p>
      </Card>
      <form className="flex flex-col gap-4" onSubmit={(event) => void accept(event)}>
        <Field label={t('profileName')}>
          <TextInput value={name} maxLength={200} onChange={(event) => setName(event.target.value)} />
        </Field>
        <div className="flex flex-wrap gap-2">
          <Button type="submit" variant="primary">
            {t('trustAccept')}
          </Button>
          <Button onClick={() => void reject()}>{t('trustReject')}</Button>
        </div>
      </form>
    </Layout>
  );
}

/** offline.html (spec DSK §4.2 step 4): countdown to the next automatic attempt, retry now, switch site. */
export function OfflinePage(props: PageProps & { now?: () => number }) {
  const { api, t } = props;
  const [state, setState] = useState<OfflineView | undefined>(undefined);
  const [, tick] = useState(0);
  useEffect(() => {
    const refresh = () => void api.offlineState().then(setState);
    refresh();
    const timer = setInterval(() => {
      refresh();
      tick((n) => n + 1);
    }, 1_000);
    return () => clearInterval(timer);
  }, [api]);
  const now = (props.now ?? Date.now)();
  const next = state?.retry?.nextAttemptAt;
  return (
    <Layout title={t('offlineTitle')}>
      <p>{t('offlineIntro', { name: state?.profileName ?? '' })}</p>
      <p aria-live="polite" className="text-wp-text-muted">
        {state?.retry?.attempting === true
          ? t('offlineTrying')
          : next !== undefined
            ? t('offlineNext', { seconds: Math.max(0, Math.ceil((next - now) / 1_000)) })
            : ''}
      </p>
      <div className="flex flex-wrap gap-2">
        <Button
          variant="primary"
          disabled={state?.retry?.attempting === true}
          onClick={() => void api.retryNow().then(() => api.offlineState().then(setState))}
        >
          {t('retryNow')}
        </Button>
        <Button onClick={() => go(props, 'profiles.html')}>{t('switchSite')}</Button>
      </div>
    </Layout>
  );
}

/** about.html: versions and installation identifier (for support). */
export function AboutPage(props: PageProps) {
  const { api, t } = props;
  const [about, setAbout] = useState<AboutInfo | undefined>(undefined);
  const [active, setActive] = useState<string | undefined>(undefined);
  useEffect(() => {
    void api.about().then(setAbout);
    void api.profiles().then((profiles) => setActive(profiles.find((profile) => profile.active)?.id));
  }, [api]);
  return (
    <Layout title={t('aboutTitle')}>
      {about !== undefined && (
        <dl className="[&>dd]:mb-2 [&>dt]:font-semibold">
          <dt>{t('shellVersion')}</dt>
          <dd>
            <Exact>{`${about.shellVersion} (Electron ${about.electron}, Chromium ${about.chrome}, Node.js ${about.node})`}</Exact>
          </dd>
          <dt>{t('instanceId')}</dt>
          <dd>
            <Exact>{about.clientInstanceId}</Exact>
          </dd>
        </dl>
      )}
      {about !== undefined && <p>{about.tokensPersistent ? t('tokensPersistent') : t('tokensMemory')}</p>}
      <WorkstationSection {...props} />
      <Button
        className="self-start"
        onClick={() => (active === undefined ? go(props, 'profiles.html') : void api.connect(active))}
      >
        {t('back')}
      </Button>
    </Layout>
  );
}

const kioskErrors: Record<Exclude<KioskExitResult, 'ok'>, Parameters<Translate>[0]> = {
  denied: 'kioskDenied',
  unreachable: 'kioskUnreachable',
  locked: 'kioskLocked',
};

/** kiosk-exit.html: an administrator signs in to leave kiosk mode (spec DSK §12); shown in its own small window. */
export function KioskExitPage(props: PageProps) {
  const { api, t } = props;
  const [login, setLogin] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<Exclude<KioskExitResult, 'ok'> | undefined>(undefined);
  const [busy, setBusy] = useState(false);
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    const result = await api.kioskExit(login, password).catch((): KioskExitResult => 'unreachable');
    setPassword('');
    setBusy(false);
    setError(result === 'ok' ? undefined : result);
  };
  return (
    <Layout title={t('kioskExitTitle')}>
      <p>{t('kioskExitIntro')}</p>
      <form className="flex flex-col gap-4" onSubmit={(event) => void submit(event)}>
        <Field label={t('kioskLogin')}>
          <TextInput
            name="login"
            autoComplete="off"
            value={login}
            onChange={(event) => setLogin(event.target.value)}
            required
          />
        </Field>
        <Field label={t('kioskPassword')}>
          <PasswordInput
            name="password"
            autoComplete="off"
            value={password}
            onChange={(event) => setPassword(event.target.value)}
            required
          />
        </Field>
        {error !== undefined && <Message tone="error">{t(kioskErrors[error])}</Message>}
        <div className="flex flex-wrap gap-2">
          <Button type="submit" variant="primary" disabled={busy || login === '' || password === ''}>
            {t('kioskExitSubmit')}
          </Button>
          <Button onClick={() => void api.kioskCancel()}>{t('kioskCancel')}</Button>
        </div>
      </form>
    </Layout>
  );
}

const enrolErrors: Record<NonNullable<WorkstationView['error']>, Parameters<Translate>[0]> = {
  invalidCode: 'enrolInvalidCode',
  unavailable: 'workstationUnavailable',
  unreachable: 'enrolUnreachable',
  rejected: 'enrolRejected',
  invalidCertificate: 'enrolInvalidCertificate',
};

/** About page: the active site's workstation identity and enrolment with a one-time code (spec DSK §11). */
function WorkstationSection(props: PageProps) {
  const { api, t } = props;
  const [view, setView] = useState<WorkstationView | undefined>(undefined);
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    void api.workstation().then(setView);
  }, [api]);
  if (view === undefined) {
    return null;
  }
  const enrol = async (event: FormEvent) => {
    event.preventDefault();
    setBusy(true);
    const next = await api.enrollWorkstation(code).catch(() => ({ ...view, error: 'unreachable' as const }));
    setBusy(false);
    if (next !== undefined) {
      setView(next);
      if (next.error === undefined) {
        setCode('');
      }
    }
  };
  const id = view.workstationId ?? '';
  const date = view.notAfter === undefined ? '' : new Date(view.notAfter).toLocaleDateString();
  return (
    <Card title={t('workstationTitle')}>
      <p>{t('workstationFor', { site: view.profileName })}</p>
      <p>
        {view.state === 'unavailable'
          ? t('workstationUnavailable')
          : view.state === 'notEnrolled'
            ? t('workstationNotEnrolled')
            : view.expired === true
              ? t('workstationExpired', { id })
              : t('workstationEnrolled', { id, date })}
      </p>
      {view.state !== 'unavailable' && (
        <form className="flex flex-col items-start gap-3" onSubmit={(event) => void enrol(event)}>
          <Field label={t('enrolCode')} className="w-full">
            <TextInput
              name="code"
              autoComplete="off"
              dir="ltr"
              value={code}
              onChange={(event) => setCode(event.target.value)}
              required
            />
          </Field>
          {view.error !== undefined && (
            <Message tone="error" className="w-full">
              {t(enrolErrors[view.error])}
            </Message>
          )}
          <Button type="submit" disabled={busy || code.trim() === ''}>
            {t('enrol')}
          </Button>
        </form>
      )}
    </Card>
  );
}
