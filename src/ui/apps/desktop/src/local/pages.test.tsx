// @vitest-environment happy-dom
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ShellPagesApi, TrustPageModel } from '../shared/shell.ts';
import { OfflinePage, ProfilesPage, TrustPage } from './Pages.tsx';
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
});
