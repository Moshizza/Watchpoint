import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ConnectionRecord } from './integrations/integrationsApi.ts';
import { connection, integrationPermissions, renderIntegrations } from './test-support/integrations.tsx';

const page = '/config/integrations/connections/c1';
const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');

const uses = {
  count: 3,
  references: [
    { kind: 'alarms.rule', id: 'r1', name: 'Door forced' },
    { kind: 'synoptics.synoptic', id: 'p1', name: 'Ground floor' },
  ],
  more: 1,
};

/** The page over a server that deletes when `finish` is called. */
async function open(
  options: { devices?: number; permissions?: string[]; live?: ConnectionRecord; answer?: () => unknown } = {},
) {
  let current: ConnectionRecord | undefined = options.live ?? connection();
  let finish: () => void = () => undefined;
  const done = new Promise<void>((resolve) => {
    finish = resolve;
  });
  const h = await renderIntegrations({
    initialEntries: [page],
    permissions: options.permissions ?? integrationPermissions,
    routes: {
      'GET /api/v1/connections': () => ({ items: current === undefined ? [] : [current], nextCursor: null }),
      'GET /api/v1/connections/{id}': () => current ?? problem(404, 'irt.connection.not_found', { connection: 'c1' }),
      'GET /api/v1/connections/{id}/deletion': () => {
        const devices = options.devices ?? 1234;
        return {
          servers: devices === 0 ? 0 : 1,
          devices,
          uses: devices === 0 ? { count: 0, references: [], more: 0 } : uses,
        };
      },
      'DELETE /api/v1/connections/{id}': async () => {
        await done;
        const answer = options.answer?.();
        if (answer === undefined) {
          current = undefined;
        }
        return answer ?? {};
      },
    },
  });
  return {
    h,
    finish,
    set: (next: ConnectionRecord | undefined) => {
      current = next;
    },
    deletions: () =>
      h.server.requests
        .filter((r) => r.method === 'DELETE' && r.url.pathname.startsWith('/api/v1/connections'))
        .map((r) => r.url.pathname + r.url.search),
  };
}

const ask = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.click(await screen.findByRole('button', { name: 'Delete' }));
  const dialog = await screen.findByTestId('confirm-dialog');
  await within(dialog).findByTestId('deletion-devices');
  return dialog;
};

afterEach(() => {
  vi.restoreAllMocks();
});

describe('deleting a connection', () => {
  it('UIF-U-230 says before the confirmation what goes, what uses it and what stays', async () => {
    const user = userEvent.setup();
    const { finish, deletions } = await open();
    const dialog = await ask(user);
    const text = plain(dialog.textContent);
    expect(text).toContain('1,234 devices are deleted with it');
    expect(text).toContain('Door forced');
    expect(text).toContain('Ground floor');
    expect(text).toContain('And 1 more that you are not shown');
    expect(text).toContain('What was recorded stays');
    expectNoUntranslatedText(document.body);
    expect((await axe.run(dialog)).violations).toEqual([]);

    // Not before the person says that they read the number.
    const confirm = within(dialog).getByTestId('dialog-confirm');
    expect(confirm).toHaveProperty('disabled', true);
    await user.click(within(dialog).getByRole('checkbox', { name: /1,234/ }));
    await user.click(confirm);

    expect(plain((await screen.findByTestId('connection-deleting')).textContent)).toContain('being deleted');
    expect(deletions()).toEqual(['/api/v1/connections/c1?deleteDevices=true']);
    expect(screen.queryByRole('button', { name: 'Delete' })).toBeNull();
    finish();
    await screen.findByRole('heading', { name: 'Connections' });
    expect(screen.queryByTestId('connection-deleting')).toBeNull();
  });

  it('UIF-U-231 a deletion that is refused says why, and the connection is there again', async () => {
    const user = userEvent.setup();
    const { finish } = await open({ devices: 0, answer: () => problem(409, 'registry.write.busy') });
    const dialog = await ask(user);
    // Nothing goes with it: no number to confirm.
    expect(within(dialog).queryByRole('checkbox')).toBeNull();
    await user.click(within(dialog).getByTestId('dialog-confirm'));
    await screen.findByTestId('connection-deleting');
    finish();
    await screen.findByTestId('config-error');
    expect(await screen.findByRole('button', { name: 'Delete' })).toHaveProperty('disabled', false);
  });

  it('UIF-U-232 a page opened while the deletion runs says so and leads back to the list', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const { set, deletions } = await open({ live: { ...connection(), deleting: true } });
      await screen.findByTestId('connection-deleting');
      set(undefined);
      await vi.advanceTimersByTimeAsync(2_500);
      await waitFor(() => {
        expect(screen.queryByTestId('connection-deleting')).toBeNull();
      });
      await screen.findByRole('heading', { name: 'Connections' });
      expect(deletions()).toEqual([]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIF-U-234 the list marks a connection that is being deleted', async () => {
    await renderIntegrations({
      initialEntries: ['/config/integrations'],
      connections: [{ ...connection(), deleting: true }],
    });
    const mark = await screen.findByTestId('deleting-c1');
    expect(mark.textContent).toBe('being deleted');
    expect(screen.queryByTestId('state-c1')).toBeNull();
  });

  it('UIF-U-233 who may not edit integrations sees no delete button', async () => {
    await open({ permissions: integrationPermissions.filter((p) => p !== 'config.integrations.edit') });
    await screen.findByRole('button', { name: 'Restart' });
    expect(screen.queryByRole('button', { name: 'Delete' })).toBeNull();
  });
});
