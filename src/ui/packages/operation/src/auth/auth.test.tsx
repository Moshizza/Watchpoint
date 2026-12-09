import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { problem, renderOperation, tokens } from '../test-support/harness.tsx';

async function signIn(user: ReturnType<typeof userEvent.setup>, password = 'secret') {
  await user.type(await screen.findByLabelText('Login'), 'admin');
  await user.type(screen.getByLabelText('Password'), password);
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
}

describe('sign-in', () => {
  it('UIO-U-001 sign-in success navigates to the last route', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      initialEntries: ['/sign-in'],
      storage: { 'wp.user-1.lastRoute': JSON.stringify('/devices/abc') },
      routes: { 'GET /api/v1/devices/{id}': () => ({}) },
    });

    await waitFor(() => {
      expect(screen.getByTestId('site-name').textContent).toBe('Main campus');
    });
    await signIn(user);

    await waitFor(() => {
      expect(h.auth.session?.sessionId).toBe('session-1');
    });
    await waitFor(() => {
      expect(screen.queryByLabelText('Login')).toBeNull();
    });
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/auth/sign-in')).toBe(true);
    // The last route was opened: the device page asked for that device.
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/devices/abc')).toBe(true);
    });
  });

  it('UIO-U-001 without a last route sign-in goes to the explorer', async () => {
    const user = userEvent.setup();
    await renderOperation({
      initialEntries: ['/sign-in'],
      routes: { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }) },
    });

    await signIn(user);

    await waitFor(() => {
      expect(screen.queryByLabelText('Login')).toBeNull();
    });
  });

  it('UIO-U-002 sign-in errors are translated (invalid credentials, locked with time, disabled)', async () => {
    const user = userEvent.setup();
    let code = 'identity.signin.invalid_credentials';
    let args: Record<string, string> = {};
    await renderOperation({
      initialEntries: ['/sign-in'],
      routes: { 'POST /api/v1/auth/sign-in': () => problem(401, code, { args }) },
    });

    await signIn(user, 'wrong');
    expect((await screen.findByRole('alert')).textContent).toBe('The login name or password is incorrect.');

    code = 'identity.signin.locked';
    args = { until: '10:42' };
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    await waitFor(() => {
      expect(screen.getByRole('alert').textContent).toContain('This account is locked until');
    });
    expect(screen.getByRole('alert').textContent).toContain('10:42');

    code = 'identity.signin.disabled';
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    await waitFor(() => {
      expect(screen.getByRole('alert').textContent).toBe('This account is disabled.');
    });
  });

  it('UIO-U-002 an active maintenance shows the full-page message', async () => {
    const user = userEvent.setup();
    await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        'POST /api/v1/auth/sign-in': () =>
          problem(503, 'maintenance.active', { args: { startedBy: 'Alice', reason: 'Upgrade', expectedEnd: '18:00' } }),
      },
    });

    await signIn(user);

    expect(await screen.findByText('Maintenance in progress')).not.toBeNull();
    expect(screen.getByText(/Alice/)).not.toBeNull();
    expect(screen.getByText(/Upgrade/)).not.toBeNull();
    expect(screen.getByText(/18:00/)).not.toBeNull();
  });

  it('UIO-U-003 the change-password step shows the policy field errors', async () => {
    const user = userEvent.setup();
    let attempt = 0;
    const h = await renderOperation({
      initialEntries: ['/sign-in'],
      routes: {
        'POST /api/v1/auth/sign-in': () => ({ next: 'changePassword', changeToken: 'c-1' }),
        'POST /api/v1/auth/change-password': () => {
          attempt += 1;
          return attempt === 1
            ? problem(400, 'common.validation.failed', {
                errors: [{ path: '/password', code: 'identity.password.too_short', args: { min: 12 } }],
              })
            : tokens();
        },
        'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
      },
    });

    await signIn(user);
    await user.type(await screen.findByLabelText('New password'), 'short');
    await user.type(screen.getByLabelText('Confirm new password'), 'other');
    await user.click(screen.getByRole('button', { name: 'Change password' }));
    expect(await screen.findByText('The passwords do not match.')).not.toBeNull();

    await user.clear(screen.getByLabelText('Confirm new password'));
    await user.type(screen.getByLabelText('Confirm new password'), 'short');
    await user.click(screen.getByRole('button', { name: 'Change password' }));
    expect(await screen.findByText(/at least 12 characters/)).not.toBeNull();

    await user.click(screen.getByRole('button', { name: 'Change password' }));
    await waitFor(() => {
      expect(h.auth.session?.sessionId).toBe('session-1');
    });
  });

  it('UIO-U-004 switching the language on the sign-in page applies RTL for Arabic', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({ initialEntries: ['/sign-in'] });
    await screen.findByLabelText('Login');

    await user.selectOptions(screen.getByLabelText('Language'), 'ar');

    await waitFor(() => {
      expect(document.documentElement.dir).toBe('rtl');
    });
    expect(document.documentElement.lang).toBe('ar');
    expect(h.storage.get('wp.language')).toBe('ar');
    await user.selectOptions(screen.getByLabelText('اللغة'), 'fr');
    await waitFor(() => {
      expect(document.documentElement.dir).toBe('ltr');
    });
    expect(await screen.findByLabelText('Identifiant')).not.toBeNull();
  });
});

describe('session events', () => {
  it('UIO-U-005 a session revoked closing returns to the sign-in page with a message', async () => {
    const h = await renderOperation({
      signedIn: true,
      initialEntries: ['/explore'],
      routes: { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }) },
    });
    await waitFor(() => {
      expect(screen.queryByLabelText('Login')).toBeNull();
    });

    act(() => {
      h.sessionEvents.emit('sessionRevoked');
    });

    expect(await screen.findByLabelText('Login')).not.toBeNull();
    expect(screen.getByRole('status').textContent).toBe('Your session was closed. Please sign in again.');
    expect(h.auth.session).toBeUndefined();
  });

  it('UIO-U-006 the idle lock overlay appears after the idle time and unlocks with the password', async () => {
    const user = userEvent.setup();
    const h = await renderOperation({
      signedIn: true,
      idleLockMs: 150,
      initialEntries: ['/explore'],
      routes: { 'GET /api/v1/locations': () => ({ items: [], nextCursor: null }) },
    });

    const dialog = await screen.findByRole('dialog', { name: 'Session locked' }, { timeout: 2_000 });
    expect(dialog.textContent).toContain('admin');

    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Unlock' }));

    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'Session locked' })).toBeNull();
    });
    expect(h.server.requests.filter((r) => r.url.pathname === '/api/v1/auth/sign-in')).toHaveLength(2);
  });
});
