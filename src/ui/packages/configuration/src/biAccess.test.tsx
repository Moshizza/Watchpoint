import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { Schemas } from '@watchpoint/api-client';
import { json, type Handler } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it, vi } from 'vitest';
import { renderConfig } from './test-support/fixtures.tsx';

type Access = Schemas['BiAccessDto'];
type Database = Schemas['BiDatabaseDto'];

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');

const database = (extra: Partial<Database> = {}): Database => ({
  host: 'db.example.com',
  port: 5432,
  name: 'watchpoint',
  viewsReady: true,
  roleExists: false,
  enabled: false,
  roleUnsafe: false,
  canManage: true,
  connections: 0,
  commands: null,
  close: null,
  ...extra,
});
const access = (...databases: Database[]): Access => ({
  role: 'watchpoint_bi',
  enabled: databases.every((d) => d.enabled),
  version: 'seen-1',
  databases,
});
const page = (routes: Record<string, Handler>, permissions = ['admin.bi.manage']) =>
  renderConfig({
    registry: true,
    permissions,
    initialEntries: ['/config/bi-access'],
    routes,
  });

describe('access for BI tools', () => {
  it('UIF-U-236 switches the access on, shows the password once, renews and switches off with a confirmation', async () => {
    let state = database();
    let passwords = 0;
    let off = 0;
    await page({
      'GET /api/v1/reports/bi': () => access(state),
      'POST /api/v1/reports/bi/password': () => {
        passwords += 1;
        state = database({ roleExists: true, enabled: true, connections: 2 });
        return json({ password: `made-${String(passwords)}` });
      },
      'DELETE /api/v1/reports/bi/password': () => {
        off += 1;
        state = database({ roleExists: true });
        return new Response(null, { status: 204 });
      },
    });
    const card = await screen.findByTestId('bi-database-watchpoint');
    expect(plain(card.textContent)).toContain('db.example.com');
    expect(plain(card.textContent)).toContain('watchpoint_bi');
    expect(screen.getByTestId('bi-state').dataset['state']).toBe('off');
    expect(screen.queryByRole('button', { name: 'Switch off' })).toBeNull();
    expectNoUntranslatedText(document.body);

    const user = userEvent.setup();
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    await user.click(screen.getByRole('button', { name: 'Switch on' }));
    const dialog = await screen.findByTestId('bi-password');
    expect(within(dialog).getByTestId('bi-password-value').textContent).toBe('made-1');
    await user.click(within(dialog).getByRole('button', { name: 'Copy' }));
    expect(writeText).toHaveBeenCalledWith('made-1');
    await user.keyboard('{Escape}');
    await waitFor(() => {
      expect(document.body.textContent).not.toContain('made-1');
    });
    await waitFor(() => {
      expect(screen.getByTestId('bi-state').dataset['state']).toBe('on');
    });
    expect(plain(screen.getByTestId('bi-database-watchpoint').textContent)).toContain('2 open connections');

    await user.click(screen.getByRole('button', { name: 'New password' }));
    expect(passwords).toBe(1);
    await user.click(within(await screen.findByTestId('confirm-dialog')).getByRole('button', { name: 'New password' }));
    expect((await screen.findByTestId('bi-password-value')).textContent).toBe('made-2');
    await user.keyboard('{Escape}');

    await user.click(await screen.findByRole('button', { name: 'Switch off' }));
    expect(off).toBe(0);
    await user.click(within(await screen.findByTestId('confirm-dialog')).getByRole('button', { name: 'Switch off' }));
    await waitFor(() => {
      expect(screen.getByTestId('bi-state').dataset['state']).toBe('off');
    });
    expect(off).toBe(1);
  });

  it('UIF-U-236 says what an administrator of the database has to run where the node may not make users', async () => {
    const commands = { enable: 'CREATE ROLE watchpoint_bi;', renew: 'set the password', disable: 'take the login' };
    await page({ 'GET /api/v1/reports/bi': () => access(database({ canManage: false, commands })) });
    const card = await screen.findByTestId('bi-database-watchpoint');
    expect(card.textContent).toContain(commands.enable);
    expect(card.textContent).not.toContain(commands.disable);
    expect(screen.queryByRole('button', { name: 'Switch on' })).toBeNull();
    expectNoUntranslatedText(document.body);

    cleanup();
    const on = database({ canManage: false, commands, roleExists: true, enabled: true });
    await page({ 'GET /api/v1/reports/bi': () => access(on) });
    const later = await screen.findByTestId('bi-database-watchpoint');
    expect(later.textContent).toContain(commands.renew);
    expect(later.textContent).toContain(commands.disable);
    expect(later.textContent).not.toContain(commands.enable);
  });

  it('UIF-U-236 says why it cannot be switched on, and what went wrong', async () => {
    const show = (state: Database) =>
      page({
        'GET /api/v1/reports/bi': () => access(state),
        'POST /api/v1/reports/bi/password': () => json({ status: 503, code: 'reports.bi.failed' }, 503),
      });
    const button = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Switch on' });
    await show(database({ viewsReady: false }));
    await screen.findByText(/The views are not made yet/);
    expect(button().disabled).toBe(true);

    cleanup();
    await show(database({ roleExists: true, roleUnsafe: true }));
    expect(plain((await screen.findByRole('alert')).textContent)).toContain('watchpoint_bi that can do more');
    expect(button().disabled).toBe(true);

    cleanup();
    await show(database());
    await screen.findByTestId('bi-database-watchpoint');
    expect(button().disabled).toBe(false);
    await userEvent.setup().click(button());
    await screen.findByText(/could not be reached or refused the change/);
    expect(screen.queryByTestId('bi-password')).toBeNull();
  });

  it('UIF-U-236 sends what was seen, and lets the password be copied by hand where the browser refuses', async () => {
    const h = await page({
      'GET /api/v1/reports/bi': () => access(database()),
      'POST /api/v1/reports/bi/password': () => json({ password: 'made-1' }),
    });
    const user = userEvent.setup();
    Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    await user.click(await screen.findByRole('button', { name: 'Switch on' }));
    const dialog = await screen.findByTestId('bi-password');
    await user.click(within(dialog).getByRole('button', { name: 'Copy' }));
    await within(dialog).findByText(/The password is selected/);
    expect(window.getSelection()?.toString()).toBe('made-1');
    expect(within(dialog).queryByRole('button', { name: 'Copied' })).toBeNull();
    const sent = h.server.requests.find((r) => r.method === 'POST' && r.url.pathname.endsWith('/bi/password'));
    expect(sent?.body).toEqual({ version: 'seen-1' });
  });

  it('UIF-U-236 says what everybody may still do, and what an administrator runs against it', async () => {
    await page({
      'GET /api/v1/reports/bi': () => access(database({ roleExists: true, enabled: true, close: 'REVOKE it;' })),
    });
    const card = await screen.findByTestId('bi-database-watchpoint');
    expect(card.textContent).toContain('REVOKE it;');
    expect(card.textContent).toContain('large objects');
    await screen.findByText(/make a new one/);
    await screen.findByText(/temporary tables/);
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-236 nothing without admin.bi.manage', async () => {
    const h = await page({ 'GET /api/v1/reports/bi': () => access(database()) }, ['admin.health.view']);
    await waitFor(() => {
      expect(h.server.requests.length).toBeGreaterThan(0);
    });
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/reports/bi')).toBe(false);
    expect(screen.queryByTestId('bi-database-watchpoint')).toBeNull();
  });
});
