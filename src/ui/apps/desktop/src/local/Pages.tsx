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
    <main className="page">
      <h1>{props.title}</h1>
      {props.children}
    </main>
  );
}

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
      {profiles?.length === 0 && <p className="muted">{t('noSites')}</p>}
      <ul className="sites">
        {profiles?.map((profile) => (
          <li key={profile.id} className="site">
            <div className="site-main">
              <strong>{profile.name}</strong>
              {profile.active && <span className="badge">{t('active')}</span>}
              {profile.readOnly && <span className="badge">{t('managed')}</span>}
              <div className="muted ltr">{profile.urls.join(', ')}</div>
              <div className="muted">
                {profile.trustMode === 'pinnedCa'
                  ? t('trustPinned', { fingerprint: profile.formattedFingerprint ?? '' })
                  : t('trustSystem')}
              </div>
            </div>
            <div className="actions">
              <button type="button" onClick={() => void api.connect(profile.id)}>
                {t('connect')}
              </button>
              {!profile.readOnly && (
                <button type="button" className="secondary" onClick={() => void remove(profile)}>
                  {t('remove')}
                </button>
              )}
            </div>
          </li>
        ))}
      </ul>
      <section className="found" aria-labelledby="found-title" aria-busy={found === undefined}>
        <h2 id="found-title">{t('sitesFound')}</h2>
        {found === undefined && <p className="muted">{t('searching')}</p>}
        {discovered?.length === 0 && <p className="muted">{t('noSitesFound')}</p>}
        <ul className="sites">
          {discovered?.map((site) => (
            <li key={site.url} className="site" data-testid="found-site">
              <div className="site-main">
                <strong>{site.site ?? site.name}</strong>
                {site.node !== undefined && <div className="muted">{t('foundNode', { node: site.node })}</div>}
                <div className="muted ltr">{site.url}</div>
              </div>
              <div className="actions">
                <button
                  type="button"
                  disabled={busy}
                  onClick={() => {
                    setUrl(site.url);
                    void probe(site.url);
                  }}
                >
                  {t('use')}
                </button>
              </div>
            </li>
          ))}
        </ul>
      </section>
      <form className="add" onSubmit={(event) => void add(event)}>
        <h2>{t('addSite')}</h2>
        <label htmlFor="url">{t('siteUrl')}</label>
        <input
          id="url"
          className="ltr"
          type="url"
          required
          value={url}
          placeholder={t('siteUrlHint')}
          onChange={(event) => setUrl(event.target.value)}
        />
        <button type="submit" disabled={busy}>
          {busy ? t('adding') : t('add')}
        </button>
        {error !== undefined && (
          <p role="alert" className="error">
            {t(errorKeys[error])}
          </p>
        )}
      </form>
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
    <button type="button" className="secondary" onClick={() => go(props, 'profiles.html')}>
      {t('backToSites')}
    </button>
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
        <div role="alert" className="danger">
          <p>{t('changedIntro', { name: model.profileName })}</p>
          <dl>
            <dt>{t('changedExpected')}</dt>
            <dd className="fingerprint ltr">{model.expected}</dd>
            <dt>{t('changedPresented')}</dt>
            <dd className="fingerprint ltr">{model.presented ?? t('changedNone')}</dd>
          </dl>
          <p>{t('changedAdvice')}</p>
        </div>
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
      <h2>{t('fingerprint')}</h2>
      <p className="fingerprint ltr" data-testid="fingerprint">
        {model.formattedFingerprint}
      </p>
      <form onSubmit={(event) => void accept(event)}>
        <label htmlFor="name">{t('profileName')}</label>
        <input id="name" value={name} maxLength={200} onChange={(event) => setName(event.target.value)} />
        <div className="actions">
          <button type="submit">{t('trustAccept')}</button>
          <button type="button" className="secondary" onClick={() => void reject()}>
            {t('trustReject')}
          </button>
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
      <p aria-live="polite" className="muted">
        {state?.retry?.attempting === true
          ? t('offlineTrying')
          : next !== undefined
            ? t('offlineNext', { seconds: Math.max(0, Math.ceil((next - now) / 1_000)) })
            : ''}
      </p>
      <div className="actions">
        <button
          type="button"
          disabled={state?.retry?.attempting === true}
          onClick={() => void api.retryNow().then(() => api.offlineState().then(setState))}
        >
          {t('retryNow')}
        </button>
        <button type="button" className="secondary" onClick={() => go(props, 'profiles.html')}>
          {t('switchSite')}
        </button>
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
        <dl>
          <dt>{t('shellVersion')}</dt>
          <dd className="ltr">{`${about.shellVersion} (Electron ${about.electron}, Chromium ${about.chrome}, Node.js ${about.node})`}</dd>
          <dt>{t('instanceId')}</dt>
          <dd className="ltr">{about.clientInstanceId}</dd>
        </dl>
      )}
      {about !== undefined && <p>{about.tokensPersistent ? t('tokensPersistent') : t('tokensMemory')}</p>}
      <WorkstationSection {...props} />
      <button
        type="button"
        className="secondary"
        onClick={() => (active === undefined ? go(props, 'profiles.html') : void api.connect(active))}
      >
        {t('back')}
      </button>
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
      <form onSubmit={(event) => void submit(event)}>
        <label>
          {t('kioskLogin')}
          <input
            name="login"
            autoComplete="off"
            value={login}
            onChange={(event) => setLogin(event.target.value)}
            required
          />
        </label>
        <label>
          {t('kioskPassword')}
          <input
            name="password"
            type="password"
            autoComplete="off"
            value={password}
            onChange={(event) => setPassword(event.target.value)}
            required
          />
        </label>
        {error !== undefined && <p role="alert">{t(kioskErrors[error])}</p>}
        <button type="submit" disabled={busy || login === '' || password === ''}>
          {t('kioskExitSubmit')}
        </button>
        <button type="button" className="secondary" onClick={() => void api.kioskCancel()}>
          {t('kioskCancel')}
        </button>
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
    <section aria-labelledby="workstation">
      <h2 id="workstation">{t('workstationTitle')}</h2>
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
        <form onSubmit={(event) => void enrol(event)}>
          <label htmlFor="enrol-code">{t('enrolCode')}</label>
          <input
            id="enrol-code"
            name="code"
            autoComplete="off"
            className="ltr"
            value={code}
            onChange={(event) => setCode(event.target.value)}
            required
          />
          {view.error !== undefined && <p role="alert">{t(enrolErrors[view.error])}</p>}
          <button type="submit" disabled={busy || code.trim() === ''}>
            {t('enrol')}
          </button>
        </form>
      )}
    </section>
  );
}
