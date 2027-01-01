import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { loc } from '../test-support/fixtures.ts';
import { json, page, renderOperation, tokens } from '../test-support/harness.tsx';

const nobody = new Promise<Response>(() => undefined);
const second = () => ({
  ...tokens('second'),
  sessionId: 'session-2',
  user: { ...tokens().user, id: 'user-2', login: 'second' },
});
const location = loc('l1', null, 'Vault of the first');

/** The first person sees a place; the node holds every answer back from the second one. */
async function first(options: Parameters<typeof renderOperation>[0] = {}) {
  const node = { person: 1 };
  const h = await renderOperation({
    signedIn: true,
    routes: {
      'POST /api/v1/auth/sign-in': () =>
        json({
          ...(node.person === 1 ? tokens() : second()),
          idleLock: { seconds: (options.idleLockMs ?? 900_000) / 1_000, password: true },
        }),
      'GET /api/v1/locations': () => (node.person === 1 ? page([location]) : nobody),
    },
    ...options,
  });
  await screen.findAllByText('Vault of the first');
  const signIn = async () => {
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText('Login'), 'any');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    await screen.findByRole('button', { name: /^User menu/ });
  };
  return { h, node, signIn };
}

describe('UIO-U-149 the next person at the same page', () => {
  it('UIO-U-149 sees nothing of the one before, while the node has not answered yet', async () => {
    const { h, node, signIn } = await first({ initialEntries: ['/explore/locations/l1'] });
    node.person = 2;
    await act(() => h.auth.signOut());
    expect(document.body.textContent).not.toContain('Vault of the first');
    await signIn();

    expect(h.auth.session?.user?.id).toBe('user-2');
    expect(document.body.textContent).not.toContain('Vault of the first');
    // The page of the first person is not opened for the second one either.
    await waitFor(() => {
      expect(h.storage.data.get('wp.user-2.lastRoute')).toBe('"/explore"');
    });
  });

  it('UIO-U-149 the same person goes on with the page', async () => {
    const { h, signIn } = await first({ initialEntries: ['/explore/locations/l1'] });
    await act(() => h.auth.signOut());
    await signIn();

    expect(h.storage.data.get('wp.user-1.lastRoute')).toBe('"/explore/locations/l1"');
  });

  it('UIO-U-149 an answer for the first person that comes late is not shown to the second one', async () => {
    let answer: (response: Response) => void = () => undefined;
    const late = new Promise<Response>((resolve) => (answer = resolve));
    const node = { person: 1 };
    const h = await renderOperation({
      signedIn: true,
      routes: {
        'POST /api/v1/auth/sign-in': () => json(node.person === 1 ? tokens() : second()),
        'GET /api/v1/locations': () => (node.person === 1 ? late : nobody),
      },
    });
    await screen.findByRole('button', { name: /^User menu/ });
    node.person = 2;
    await act(async () => {
      await h.auth.signIn('second', 'secret');
    });
    await act(async () => {
      answer(json(page([location])));
      await new Promise((resolve) => setTimeout(resolve, 50));
    });

    await screen.findByRole('button', { name: /^User menu/ });
    expect(document.body.textContent).not.toContain('Vault of the first');
  });

  it('UIO-U-149 unlocking keeps what the same person had on screen', async () => {
    const { h } = await first({ idleLockMs: 150 });
    const asked = () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/locations').length;
    const before = asked();
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText('Password', {}, { timeout: 2000 }), 'secret{Enter}');
    await waitFor(() => {
      expect(screen.queryByRole('dialog', { name: 'Session locked' })).toBeNull();
    });

    expect(screen.queryAllByText('Vault of the first')).not.toHaveLength(0);
    expect(asked()).toBe(before);
  });
});
