import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import { grant, renderUsers } from './test-support/users.tsx';
import type { BeyondGiverItem, GrantRecord } from './users/usersApi.ts';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const title = 'Rights beyond what their giver has now';

const item = (
  id: string,
  user: string,
  giver: string | null,
  reason: string | null,
  extra: Partial<GrantRecord> = {},
): BeyondGiverItem => ({
  user,
  giver,
  reason,
  grant: grant(id, 'operate.devices.view', { createdBy: giver, ...extra }),
});

const cells = (testId: string) =>
  within(screen.getByTestId(testId))
    .getAllByRole('cell')
    .map((cell) => plain(cell.textContent));
const options = () =>
  within(screen.getByRole('combobox', { name: 'Show' }))
    .getAllByRole('option')
    .map((option) => plain(option.textContent));

describe('grants beyond what their giver has now', () => {
  it('UIF-U-196 list on demand, page by page: user, grant, giver, time and reason; giver gone and service apart', async () => {
    const h = await renderUsers({
      initialEntries: ['/config/users'],
      beyondGiver: {
        beyondGiver: [
          item('b1', 'u2', 'u3', 'scope_wider', { constraints: { requireReason: true } }),
          item('b2', 'u2', 'u3', 'rights_edit_required'),
          item('b3', 'u3', 'u2', 'a_reason_of_later'),
        ],
        giverGone: [item('g1', 'u3', 'left-the-company', null)],
        service: [
          item('s1', 'u2', null, null, {
            sourceJson: JSON.stringify({ kind: 'directoryMapping', groupDn: 'cn=guards', templateUser: 'tpl' }),
          }),
          item('s2', 'u3', null, null, { createdAt: null }),
        ],
      },
    });
    const asked = () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/users/beyond-giver');
    const people = userEvent.setup();
    const button = await screen.findByRole('button', { name: title });
    await screen.findByText('Alice Martin');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    expect(asked()).toHaveLength(0);

    const before = h.server.requests.length;
    // Opened with the keyboard.
    button.focus();
    await people.keyboard('{Enter}');
    expect(button.getAttribute('aria-expanded')).toBe('true');
    await screen.findByTestId('beyond-giver-b1');
    const [user, right, giver, givenAt, reason] = cells('beyond-giver-b1');
    expect(user).toBe('Alice Martin');
    expect(right).toContain('Everything');
    expect(right).toContain('Reason required');
    expect(giver).toBe('Bob Durand');
    expect(givenAt).toMatch(/^12\/1\/26/);
    expect(reason).toBe('It covers more than the giver has now');
    expect(
      within(screen.getByTestId('beyond-giver-b1')).getByRole('link', { name: 'Alice Martin' }).getAttribute('href'),
    ).toBe('/config/users/u2?tab=rights');
    // A calendar can be the cause: "at this moment", not a change of their rights.
    expect(cells('beyond-giver-b2')[4]).toBe('The giver may not change rights at this moment');
    expect(options()).toEqual([
      'Beyond what the giver has now (3)',
      'The giver no longer exists (1)',
      'Given by the service (2)',
    ]);
    expect(plain(screen.getByTestId('beyond-giver-shown').textContent)).toBe('2 of 3 shown');
    expectNoUntranslatedText(document.body);

    // The next page; a reason this version has no text for shows its code.
    await people.click(screen.getByRole('button', { name: 'Load more' }));
    await screen.findByTestId('beyond-giver-b3');
    expect(cells('beyond-giver-b3')[4]).toBe('a_reason_of_later');
    expect(plain(screen.getByTestId('beyond-giver-shown').textContent)).toBe('3 of 3 shown');
    expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull();

    // The other two kinds, each apart.
    const show = screen.getByRole('combobox', { name: 'Show' });
    await people.selectOptions(show, 'giverGone');
    await screen.findByTestId('beyond-giver-g1');
    expect(screen.queryByTestId('beyond-giver-b1')).toBeNull();
    expect(cells('beyond-giver-g1').slice(2)).toEqual([
      'left-the-company',
      expect.any(String),
      'The giver no longer exists',
    ]);
    await people.selectOptions(show, 'service');
    await screen.findByTestId('beyond-giver-s1');
    expect(cells('beyond-giver-s1')[2]).toBe('The service');
    expect(cells('beyond-giver-s1')[4]).toBe('Directory group cn=guards');
    expect(cells('beyond-giver-s2').slice(2)).toEqual(['The service', '', 'No person is recorded as giver']);
    // It only reads.
    expect(h.server.requests.slice(before).filter((r) => r.method !== 'GET')).toEqual([]);
  });

  it('UIF-U-197 needs config.rights.view; an empty list is said', async () => {
    const without = await renderUsers({ initialEntries: ['/config/users'], permissions: ['config.users.view'] });
    await screen.findByText('Alice Martin');
    expect(screen.queryByTestId('beyond-giver')).toBeNull();
    without.unmount();

    await renderUsers({
      initialEntries: ['/config/users'],
      permissions: ['config.users.view', 'config.rights.view'],
    });
    await userEvent.click(await screen.findByRole('button', { name: title }));
    await waitFor(() => {
      expect(screen.getByRole('status').textContent).toBe('There is no such right.');
    });
    expect(screen.queryByTestId('beyond-giver-grid')).toBeNull();
  });
});
