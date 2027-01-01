import { act, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { json, renderOperation, tokens } from '../test-support/harness.tsx';

const superseded = () =>
  json({ status: 409, code: 'identity.refresh.superseded', messageKey: 'errors.x', args: {}, traceId: 't' }, 409);

/** The app starts with a session: the node answers `superseded` for that long. */
async function start(kind: 'desktop' | 'web', supersededFor: number) {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  const until = Date.now() + supersededFor;
  const saveRefreshToken = vi.fn(() => Promise.resolve());
  const h = await renderOperation({
    platform: {
      kind,
      tokenStore: { loadRefreshToken: () => Promise.resolve('stored'), saveRefreshToken, csrfToken: () => 'csrf' },
    },
    initialEntries: ['/explore'],
    routes: { 'POST /api/v1/auth/refresh': () => (Date.now() < until ? superseded() : json(tokens())) },
  });
  /** Second by second: what React draws at the end of one `act` may ask for more. */
  const pass = async (seconds: number) => {
    for (let i = 0; i < seconds; i++) {
      await act(() => vi.advanceTimersByTimeAsync(1_000));
    }
  };
  const asked = () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/auth/refresh').length;
  return { h, pass, asked, saveRefreshToken };
}

afterEach(() => {
  vi.useRealTimers();
});

describe.each(['desktop', 'web'] as const)('UIO-U-152 a start a moment after a lost answer, %s', (kind) => {
  it('UIO-U-152 says that it is connecting, and goes on with the session without the form', async () => {
    const { h, pass } = await start(kind, 10_000);
    for (let i = 0; i < 9; i++) {
      await pass(1);
      expect(screen.getByRole('status').textContent).toBe('Connecting');
      expect(screen.queryByLabelText('Password')).toBeNull();
    }
    await pass(4);

    expect(h.auth.session?.sessionId).toBe('session-1');
    expect(screen.queryByLabelText('Password')).toBeNull();
    expect(screen.getByRole('button', { name: /^User menu/ })).toBeDefined();
  });

  it('UIO-U-152 the form comes when the moment is over and the node still gives nothing; the token stays', async () => {
    const { pass, asked, saveRefreshToken } = await start(kind, Number.MAX_SAFE_INTEGER);
    await pass(11);
    expect(screen.queryByLabelText('Password')).toBeNull();
    await pass(5);
    expect(screen.getByLabelText('Password')).toBeDefined();
    expect(saveRefreshToken).not.toHaveBeenCalled();

    // The page does not go on asking behind the form.
    const before = asked();
    await pass(30);
    expect(asked()).toBe(before);
  });
});
