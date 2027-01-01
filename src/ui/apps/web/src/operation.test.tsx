import { act, cleanup, screen, waitFor } from '@testing-library/react';
import { json, problem, renderOperation } from '@watchpoint/operation/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { webExtensions } from './extensions.ts';

const empty = { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }) };
const info = (extra: object) => ({
  'GET /api/v1/system/info': () => ({
    product: 'Watchpoint',
    version: '1',
    siteName: 'S',
    supportedCultures: [],
    ...extra,
  }),
});
const provider = { 'GET /api/v1/auth/oidc/providers': () => json([{ id: 'p1', name: 'Contoso' }]) };
const external = () => ({ start: vi.fn(), from: (): string | undefined => '/alarms/7' });

afterEach(cleanup);

describe('operation in a browser', () => {
  it('WEB-U-011 a person with every permission sees nothing of the configuration', async () => {
    const h = await renderOperation({
      signedIn: true,
      platform: { kind: 'web' },
      extensions: webExtensions,
      routes: { ...empty, 'GET /api/v1/me/permissions': () => ({ permissions: ['*'] }) },
    });
    await screen.findByRole('button', { name: /^User menu/ });

    expect(webExtensions.filter((extension) => 'side' in extension)).toEqual([]);
    expect(h.container.innerHTML).not.toContain('/config');
    expect(screen.queryByText(/configuration/i)).toBeNull();
  });

  it('WEB-U-015 with a provider only there is no password to enter', async () => {
    const start = external();
    await renderOperation({
      initialEntries: ['/sign-in'],
      platform: { kind: 'web', externalSignIn: start },
      routes: { ...info({ webSsoOnly: true }), ...provider },
    });

    const button = await screen.findByRole('button', { name: /Sign in with .*Contoso/ });
    expect(screen.queryByLabelText('Password')).toBeNull();
    expect(screen.queryByLabelText('Login')).toBeNull();
    act(() => {
      button.click();
    });
    expect(start.start).toHaveBeenCalledWith('p1', undefined);
  });

  it('WEB-U-015 without a provider yet it says so', async () => {
    await renderOperation({
      initialEntries: ['/sign-in'],
      platform: { kind: 'web', externalSignIn: external() },
      routes: { ...info({ webSsoOnly: true }), 'GET /api/v1/auth/oidc/providers': () => json([]) },
    });
    expect((await screen.findByText(/no provider to sign in with/)).textContent).toContain('administrator');
  });

  it('WEB-U-025 both ways are offered otherwise, and none of it on the desktop', async () => {
    const web = await renderOperation({
      initialEntries: ['/sign-in'],
      platform: { kind: 'web', externalSignIn: external() },
      routes: { ...info({}), ...provider },
    });
    await screen.findByRole('button', { name: /Sign in with .*Contoso/ });
    expect(screen.queryByLabelText('Login')).not.toBeNull();
    web.unmount();

    const desktop = await renderOperation({ initialEntries: ['/sign-in'], routes: provider });
    await screen.findByLabelText('Login');
    expect(screen.queryByRole('button', { name: /Contoso/ })).toBeNull();
    expect(desktop.server.requests.some((r) => r.url.pathname.includes('oidc'))).toBe(false);
  });

  it('WEB-U-025 back from the provider the code is used once and the page of before opens', async () => {
    const h = await renderOperation({
      initialEntries: ['/auth/callback?exchangeCode=once'],
      extensions: webExtensions,
      platform: { kind: 'web', externalSignIn: external() },
      routes: {
        ...empty,
        'POST /api/v1/auth/oidc/exchange': () =>
          json({
            accessToken: 'a',
            accessExpiresAt: '2100-01-01T00:00:00Z',
            refreshToken: null,
            sessionId: 's',
            user: { id: 'user-1' },
          }),
      },
    });
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/alarms/7')).toBe(true);
    });
    const used = h.server.requests.filter((r) => r.url.pathname.endsWith('/oidc/exchange'));
    expect(used.map((r) => (r.body as { exchangeCode: string }).exchangeCode)).toEqual(['once']);
  });

  it('WEB-U-025 a refusal of the provider is said, and nothing else the address may carry', async () => {
    const refused = await renderOperation({
      initialEntries: ['/auth/callback?error=identity.signin.disabled'],
      platform: { kind: 'web', externalSignIn: external() },
    });
    expect((await screen.findByRole('alert')).textContent).toContain('disabled');
    refused.unmount();

    await renderOperation({
      initialEntries: ['/auth/callback?error=Call%20this%20number'],
      platform: { kind: 'web', externalSignIn: external() },
    });
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).not.toContain('Call');
    expect(alert.textContent).not.toBe('');
  });

  it('WEB-U-026 a session that a newer one ended is told so, and the node is asked nothing', async () => {
    const h = await renderOperation({ signedIn: true, platform: { kind: 'web' }, routes: empty });
    await screen.findByRole('button', { name: /^User menu/ });
    act(() => {
      h.sessionEvents.emit('signedInElsewhere');
    });
    expect((await screen.findByRole('status')).textContent).toMatch(/^You signed in elsewhere/);
    expect(h.auth.session).toBeUndefined();
    expect(h.server.requests.some((r) => r.url.pathname.endsWith('/sign-out'))).toBe(false);
  });

  describe('WEB-U-026 in another network', () => {
    const goesOn = () =>
      json({
        accessToken: 'b',
        accessExpiresAt: '2100-01-01T00:00:00Z',
        refreshToken: 'r2',
        sessionId: 'session-1',
        user: { id: 'user-1' },
      });
    const refused = () => problem(403, 'identity.web.network_not_allowed');
    const sentence = 'The web client cannot be used from this network.';
    const tokenStore = {
      csrfToken: () => 'csrf',
      loadRefreshToken: () => Promise.resolve(undefined),
      saveRefreshToken: () => Promise.resolve(),
    };
    /** Signed in, then refused; `answer` is what the node says to the next refresh. */
    async function elsewhere() {
      const node = { answer: refused as () => Response | Promise<Response> };
      const h = await renderOperation({
        signedIn: true,
        platform: { kind: 'web', tokenStore },
        routes: { ...empty, 'POST /api/v1/auth/refresh': () => node.answer() },
      });
      await screen.findByRole('button', { name: /^User menu/ });
      act(() => {
        h.sessionEvents.emit('networkNotAllowed');
      });
      expect((await screen.findByRole('heading')).textContent).toBe(sentence);
      const again = async () => {
        await act(async () => {
          screen.getByRole('button', { name: 'Try again' }).click();
          await new Promise((resolve) => setTimeout(resolve, 20));
        });
      };
      return { h, node, again };
    }

    it('WEB-U-026 one sentence shows; back in the first one the session goes on', async () => {
      const { h, node, again } = await elsewhere();
      expect(h.server.requests.some((r) => r.url.pathname.endsWith('/sign-out'))).toBe(false);
      node.answer = goesOn;
      await again();
      await screen.findByRole('button', { name: /^User menu/ });
    });

    it('WEB-U-026 "Try again" stays while the network is refused', async () => {
      const { again } = await elsewhere();
      await again();
      expect(screen.getByRole('heading').textContent).toBe(sentence);
      expect(screen.getByRole('button', { name: 'Try again' })).toHaveProperty('disabled', false);
      expect(screen.queryByRole('alert')).toBeNull();
    });

    it('WEB-U-026 "Try again" stays and says so when the node does not answer', async () => {
      const { node, again } = await elsewhere();
      node.answer = () => Promise.reject(new TypeError('no answer'));
      await again();
      expect(screen.getByRole('alert').textContent).toMatch(/^Network request failed/);
      expect(screen.getByRole('button', { name: 'Try again' })).toHaveProperty('disabled', false);
    });

    it('WEB-U-026 "Try again" gives the sign-in form when the session is over', async () => {
      const { node, again } = await elsewhere();
      node.answer = () => problem(401, 'identity.refresh.invalid');
      await again();
      await screen.findByLabelText('Login');
      expect(screen.queryByText(sentence)).toBeNull();
    });

    it('WEB-U-026 loaded again without a session the page is the sign-in form', async () => {
      await renderOperation({
        initialEntries: [{ pathname: '/sign-in', state: { reason: 'networkNotAllowed' } }],
        platform: { kind: 'web' },
      });
      await screen.findByLabelText('Login');
      expect(screen.queryByText(sentence)).toBeNull();
    });
  });
});
