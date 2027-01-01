import { act, screen } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { textsLimitMs } from '@watchpoint/i18n';
import { startWebClient } from './bootstrap.tsx';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  document.body.innerHTML = '';
  history.replaceState(null, '', '/');
});

it('WEB-U-030 a page that waits for its session says so, and renews it once', async () => {
  vi.useFakeTimers({ shouldAdvanceTime: true });
  history.replaceState(null, '', '/app/web/explore');
  vi.spyOn(document, 'cookie', 'get').mockReturnValue('__Host-wp_csrf=c1');
  let answer: (response: Response) => void = () => undefined;
  let renewals = 0;
  vi.stubGlobal('fetch', (input: Request | string) => {
    const { pathname } = new URL(input instanceof Request ? input.url : input);
    if (pathname.startsWith('/hub/')) {
      return new Promise<Response>(() => undefined);
    }
    if (pathname !== '/api/v1/auth/refresh') {
      return Promise.resolve(pathname.startsWith('/api/v1/i18n/') ? json({}) : json({ items: [], nextCursor: null }));
    }
    renewals += 1;
    return new Promise<Response>((resolve) => {
      answer = resolve;
    });
  });
  const root = document.body.appendChild(document.createElement('div'));

  const started = startWebClient(root, window);
  await act(() => vi.advanceTimersByTimeAsync(1_000));
  expect(screen.getByRole('status').textContent).toBe('Connecting');

  answer(
    json({
      accessToken: 'access-1',
      accessExpiresAt: new Date(Date.now() + 600_000).toISOString(),
      refreshToken: null,
      sessionId: 's1',
      user: { id: 'u1', login: 'operator' },
      idleLock: { seconds: null, password: true },
    }),
  );
  await act(() => started);
  await act(() => vi.advanceTimersByTimeAsync(1_000));
  expect(screen.getByRole('button', { name: /^User menu/ })).toBeDefined();
  expect(renewals).toBe(1);
});

it('WEB-U-031 a node that takes the request for the texts and never answers does not keep the page waiting', async () => {
  history.replaceState(null, '', '/app/web/explore');
  const limit = new AbortController();
  const timeout = vi.spyOn(AbortSignal, 'timeout').mockReturnValue(limit.signal);
  vi.stubGlobal('fetch', (input: Request | string) => {
    const request = input instanceof Request ? input : new Request(input);
    const { pathname } = new URL(request.url);
    if (!pathname.startsWith('/api/v1/i18n/')) {
      return Promise.resolve(json(pathname.endsWith('/providers') ? [] : { siteName: 'S', items: [] }));
    }
    return new Promise<Response>((_resolve, reject) => {
      request.signal.addEventListener('abort', () => reject(new DOMException('limit', 'TimeoutError')));
    });
  });
  const root = document.body.appendChild(document.createElement('div'));

  const started = startWebClient(root, window);
  expect((await screen.findByRole('status')).textContent).toBe('Connecting');
  await act(async () => {
    limit.abort();
    await started;
  });
  expect(await screen.findByLabelText('Password')).toBeDefined();
  expect(timeout).toHaveBeenCalledWith(textsLimitMs);
});
