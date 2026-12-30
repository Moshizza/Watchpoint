import type { WatchpointDesktopBridge } from '@watchpoint/desktop/bridge';
import { afterEach, expect, it, vi } from 'vitest';
import { startDesktopUi } from './bootstrap.tsx';

const json = (body: unknown) =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** A shell that knows nobody: every question of the page gets nothing, every subscription a way to end it. */
function emptyShell(): WatchpointDesktopBridge {
  const known: Record<string, () => unknown> = {
    getInfo: () => Promise.resolve({ clientInstanceId: 'c1', shellVersion: '1.0.0', kiosk: false }),
    kind: () => 'main',
  };
  const member = (path: string): unknown =>
    new Proxy(() => undefined, {
      apply: () => known[path]?.() ?? (/^on[A-Z]/.test(path) ? () => undefined : Promise.resolve(undefined)),
      get: (_target, name) => member(String(name)),
    });
  return member('') as WatchpointDesktopBridge;
}

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it('UIO-U-179 the desktop says that it is connecting while the node does not answer, and then goes on', async () => {
  const answers: (() => void)[] = [];
  vi.stubGlobal('fetch', (input: Request | string) => {
    const { pathname } = new URL(input instanceof Request ? input.url : input);
    if (!pathname.startsWith('/api/v1/i18n/')) {
      return Promise.resolve(json({ siteName: 'S', items: [] }));
    }
    return new Promise<Response>((resolve) => answers.push(() => resolve(json({}))));
  });
  const root = document.body.appendChild(document.createElement('div'));
  const started = startDesktopUi({
    bridge: emptyShell(),
    origin: 'https://wp.test',
    storage: localStorage,
    language: 'en',
    root,
  });

  await vi.waitFor(() => expect(root.querySelector('[role="status"]')?.textContent).toBe('Connecting'));
  answers.forEach((answer) => answer());
  await started;
  await vi.waitFor(() => expect(root.querySelector('input[type="password"]')).not.toBeNull());
});
