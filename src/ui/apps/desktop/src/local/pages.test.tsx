// @vitest-environment happy-dom
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ShellPagesApi, TrustPageModel } from '../shared/shell.ts';
import { AboutPage, KioskExitPage, OfflinePage, ProfilesPage, TrustPage } from './Pages.tsx';
import { bundles, textsFor } from './texts.ts';

const { t } = textsFor('en');

function fakeApi(overrides: Partial<ShellPagesApi> = {}): ShellPagesApi {
  return {
    profiles: () => Promise.resolve([]),
    probe: () => Promise.resolve({ kind: 'trust' }),
    connect: () => Promise.resolve(),
    remove: () => Promise.resolve(),
    trustModel: () => Promise.resolve(undefined),
    acceptTrust: () => Promise.resolve({ ok: true }),
    rejectTrust: () => Promise.resolve(),
    offlineState: () => Promise.resolve({ profileName: 'Plant', retry: undefined }),
    retryNow: () => Promise.resolve(),
    about: () => Promise.reject(new Error('unused')),
    discover: () => Promise.resolve([]),
    workstation: () => Promise.resolve(undefined),
    enrollWorkstation: () => Promise.resolve(undefined),
    kioskExit: () => Promise.resolve('denied'),
    kioskCancel: () => Promise.resolve(),
    ...overrides,
  };
}

afterEach(cleanup);

describe('local pages', () => {
  it('DSK-U-005 a changed certificate blocks without any way to continue', async () => {
    const model: TrustPageModel = {
      kind: 'changed',
      profileName: 'Plant',
      expected: 'AAAA BBBB',
      presented: 'CCCC DDDD',
    };
    const acceptTrust = vi.fn(() => Promise.resolve({ ok: true }));
    render(<TrustPage api={fakeApi({ trustModel: () => Promise.resolve(model), acceptTrust })} t={t} />);
    expect((await screen.findByRole('alert')).textContent).toContain('CCCC DDDD');
    expect(screen.getAllByRole('button').map((button) => button.textContent)).toEqual([t('backToSites')]);
    expect(screen.queryByText(t('trustAccept'))).toBeNull();
    expect(acceptTrust).not.toHaveBeenCalled();
  });

  it('DSK-U-003 the first-time prompt shows the fingerprint and accepts the prompt once', async () => {
    const model: TrustPageModel = {
      kind: 'prompt',
      promptId: 'p1',
      siteName: 'Plant',
      url: 'https://wp1.site',
      formattedFingerprint: 'AB12 CD34',
    };
    const acceptTrust = vi.fn<ShellPagesApi['acceptTrust']>().mockResolvedValueOnce({ ok: false });
    render(<TrustPage api={fakeApi({ trustModel: () => Promise.resolve(model), acceptTrust })} t={t} />);
    expect((await screen.findByTestId('fingerprint')).textContent).toContain('AB12 CD34');
    await userEvent.click(screen.getByRole('button', { name: t('trustAccept') }));
    expect(acceptTrust).toHaveBeenCalledWith('p1', 'Plant');
    expect(await screen.findByText(t('trustExpired'))).toBeTruthy();
  });

  it('DSK-U-003 rejecting the prompt returns to the site list', async () => {
    const model: TrustPageModel = {
      kind: 'prompt',
      promptId: 'p1',
      siteName: undefined,
      url: 'https://wp1.site',
      formattedFingerprint: 'AB12',
    };
    const rejectTrust = vi.fn(() => Promise.resolve());
    const navigate = vi.fn();
    render(
      <TrustPage api={fakeApi({ trustModel: () => Promise.resolve(model), rejectTrust })} t={t} navigate={navigate} />,
    );
    expect(await screen.findByDisplayValue('wp1.site')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: t('trustReject') }));
    expect(rejectTrust).toHaveBeenCalledWith('p1');
    expect(navigate).toHaveBeenCalledWith('profiles.html');
  });

  it('DSK-U-019 adding a site reports refused addresses', async () => {
    render(
      <ProfilesPage api={fakeApi({ probe: () => Promise.resolve({ kind: 'error', code: 'invalidUrl' }) })} t={t} />,
    );
    expect(await screen.findByText(t('noSites'))).toBeTruthy();
    await userEvent.type(screen.getByLabelText(t('siteUrl')), 'http://wp1.site');
    await userEvent.click(screen.getByRole('button', { name: t('add') }));
    expect((await screen.findByRole('alert')).textContent).toContain(t('errorInvalidUrl'));
  });

  it('DSK-U-027 sites found on the network are offered and go through the trust flow', async () => {
    let finish: (sites: Awaited<ReturnType<ShellPagesApi['discover']>>) => void = () => undefined;
    const probe = vi.fn(() => Promise.resolve({ kind: 'trust' as const }));
    render(
      <ProfilesPage
        api={fakeApi({
          profiles: () =>
            Promise.resolve([
              {
                id: 'p1',
                name: 'Plant',
                urls: ['https://wp1.local:8443/'],
                trustMode: 'pinnedCa',
                formattedFingerprint: 'AAAA',
                readOnly: false,
                active: false,
                lastUsedAt: undefined,
              },
            ]),
          discover: () =>
            new Promise((resolve) => {
              finish = resolve;
            }),
          probe,
        })}
        t={t}
      />,
    );
    expect(await screen.findByText(t('searching'))).toBeTruthy();
    finish([
      { name: 'wp1', site: 'Plant', node: 'wp1', apiVersion: '1', url: 'https://wp1.local:8443' },
      { name: 'wp9', site: 'Warehouse', node: 'wp9', apiVersion: '1', url: 'https://wp9.local:8443' },
    ]);
    // The site already added is not offered again.
    const found = await screen.findAllByTestId('found-site');
    expect(found.map((item) => item.textContent)).toEqual([expect.stringContaining('Warehouse')]);
    expect(found[0]?.textContent).toContain(t('foundNode', { node: 'wp9' }));
    await userEvent.click(screen.getByRole('button', { name: t('use') }));
    expect(probe).toHaveBeenCalledWith('https://wp9.local:8443');
    expect((screen.getByLabelText(t('siteUrl')) as HTMLInputElement).value).toBe('https://wp9.local:8443');
  });

  it('DSK-U-027 nothing found on the network says so', async () => {
    render(<ProfilesPage api={fakeApi()} t={t} />);
    expect(await screen.findByText(t('noSitesFound'))).toBeTruthy();
  });

  it('DSK-U-017 the offline page counts down to the next attempt and retries on demand', async () => {
    const retryNow = vi.fn(() => Promise.resolve());
    const api = fakeApi({
      offlineState: () =>
        Promise.resolve({ profileName: 'Plant', retry: { attempts: 1, nextAttemptAt: 17_000, attempting: false } }),
      retryNow,
    });
    render(<OfflinePage api={api} t={t} now={() => 10_000} />);
    expect(await screen.findByText((content) => content === t('offlineNext', { seconds: 7 }))).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: t('retryNow') }));
    expect(retryNow).toHaveBeenCalledTimes(1);
  });

  it('DSK-U-019 every text exists in en, fr and ar', () => {
    const keys = Object.keys(bundles.en).sort();
    expect(Object.keys(bundles.fr).sort()).toEqual(keys);
    expect(Object.keys(bundles.ar).sort()).toEqual(keys);
    expect(textsFor('ar-MA').dir).toBe('rtl');
    expect(textsFor('fr-CA').lang).toBe('fr');
  });

  it('DSK-U-033 the kiosk exit prompt sends the administrator credentials and shows a refusal', async () => {
    const kioskExit = vi.fn<ShellPagesApi['kioskExit']>(() => Promise.resolve('denied'));
    const kioskCancel = vi.fn(() => Promise.resolve());
    render(<KioskExitPage api={fakeApi({ kioskExit, kioskCancel })} t={t} />);
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(t('kioskLogin')), 'admin');
    await user.type(screen.getByLabelText(t('kioskPassword')), 'secret');
    await user.click(screen.getByRole('button', { name: t('kioskExitSubmit') }));
    expect((await screen.findByRole('alert')).textContent).toBe(t('kioskDenied'));
    expect(kioskExit).toHaveBeenCalledWith('admin', 'secret');
    expect((screen.getByLabelText(t('kioskPassword')) as HTMLInputElement).value).toBe('');
    await user.click(screen.getByRole('button', { name: t('kioskCancel') }));
    expect(kioskCancel).toHaveBeenCalledOnce();
  });

  it('DSK-U-031 the About page enrols the workstation with a code and shows the result', async () => {
    const enrollWorkstation = vi.fn<ShellPagesApi['enrollWorkstation']>((code) =>
      Promise.resolve(
        code === 'bad'
          ? { profileName: 'Plant', state: 'notEnrolled', error: 'invalidCode' }
          : { profileName: 'Plant', state: 'enrolled', workstationId: 'WKS-7', notAfter: '2028-12-10T00:00:00Z' },
      ),
    );
    const api = fakeApi({
      about: () =>
        Promise.resolve({
          shellVersion: '1',
          electron: '1',
          chrome: '1',
          node: '1',
          clientInstanceId: 'c',
          tokensPersistent: true,
        }),
      workstation: () => Promise.resolve({ profileName: 'Plant', state: 'notEnrolled' }),
      enrollWorkstation,
    });
    render(<AboutPage api={api} t={t} />);
    const user = userEvent.setup();
    expect(await screen.findByText(t('workstationNotEnrolled'))).toBeDefined();
    await user.type(screen.getByLabelText(t('enrolCode')), 'bad');
    await user.click(screen.getByRole('button', { name: t('enrol') }));
    expect((await screen.findByRole('alert')).textContent).toBe(t('enrolInvalidCode'));
    await user.clear(screen.getByLabelText(t('enrolCode')));
    await user.type(screen.getByLabelText(t('enrolCode')), 'ABCD-EFGH-JK00');
    await user.click(screen.getByRole('button', { name: t('enrol') }));
    expect(
      await screen.findByText(
        t('workstationEnrolled', { id: 'WKS-7', date: new Date('2028-12-10T00:00:00Z').toLocaleDateString() }),
      ),
    ).toBeDefined();
    expect(enrollWorkstation).toHaveBeenLastCalledWith('ABCD-EFGH-JK00');
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
