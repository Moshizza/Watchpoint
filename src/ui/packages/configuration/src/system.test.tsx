import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { WorkstationRecord } from './system/systemApi.ts';
import { renderConfig } from './test-support/fixtures.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');

afterEach(() => {
  vi.restoreAllMocks();
});

function workstation(id: string, name: string, extra: Partial<WorkstationRecord> = {}): WorkstationRecord {
  return {
    id,
    name,
    os: 'Windows',
    osVersion: '11',
    shellVersion: '1.4.0',
    enrolledAt: '2026-12-01T08:00:00Z',
    enrolledBy: 'admin',
    lastSeenAt: '2026-12-18T09:00:00Z',
    certificateNotAfter: '2099-01-01T00:00:00Z',
    revokedAt: null,
    ...extra,
  };
}

describe('workstations', () => {
  const workstations = [
    workstation('w1', 'Control room 1'),
    workstation('w2', 'Guard post', { revokedAt: '2026-12-10T00:00:00Z', lastSeenAt: null }),
    workstation('w3', 'Old kiosk', { certificateNotAfter: '2026-01-01T00:00:00Z', enrolledBy: null }),
  ];

  it('UIF-U-121 workstations page: list and states, new enrolment code shown once, revoke with confirmation', async () => {
    let revoked: string | undefined;
    const h = await renderConfig({
      registry: true,
      permissions: ['admin.workstations.view', 'admin.workstations.manage'],
      initialEntries: ['/config/workstations'],
      routes: {
        'GET /api/v1/workstations': () => workstations.map((w) => (w.id === revoked ? { ...w, revokedAt: 'now' } : w)),
        'POST /api/v1/workstations/enrolment-codes': () =>
          json({ code: 'ABCD-EFGH-JKLM', expiresAt: '2026-12-19T15:00:00Z' }, 201),
        'POST /api/v1/workstations/{id}/revoke': ({ params }) => {
          revoked = params['id'];
          return new Response(null, { status: 204 });
        },
      },
    });
    const table = await screen.findByTestId('workstations');
    await within(table).findByText('Control room 1');
    expect(screen.getByTestId('state-w1').textContent).toBe('Active');
    expect(screen.getByTestId('state-w2').textContent).toBe('Revoked');
    expect(screen.getByTestId('state-w3').textContent).toBe('Certificate expired');
    expect(plain(screen.getByTestId('workstation-w1').textContent)).toContain('by admin');
    expect(within(screen.getByTestId('workstation-w2')).getByText('Never')).toBeTruthy();
    // A revoked workstation has nothing left to revoke.
    expect(within(screen.getByTestId('workstation-w2')).queryByRole('button', { name: /Revoke/ })).toBeNull();
    expectNoUntranslatedText(document.body);

    const user = userEvent.setup();
    const writeText = vi.fn(() => Promise.resolve());
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    await user.click(screen.getByRole('button', { name: 'New enrolment code' }));
    const dialog = await screen.findByTestId('enrolment-code');
    expect((within(dialog).getByRole('spinbutton', { name: 'Valid for (minutes)' }) as HTMLInputElement).value).toBe(
      '60',
    );
    await user.type(within(dialog).getByRole('textbox', { name: 'Workstation name (optional)' }), 'Lobby desk');
    await user.click(within(dialog).getByRole('button', { name: 'Create code' }));
    expect((await within(dialog).findByTestId('enrolment-code-value')).textContent).toBe('ABCD-EFGH-JKLM');
    expect(plain(within(dialog).getByTestId('enrolment-code-expiry').textContent)).toMatch(/^Expires /);
    const sent = h.server.requests.find((r) => r.url.pathname === '/api/v1/workstations/enrolment-codes');
    expect(sent?.body).toEqual({ name: 'Lobby desk', validMinutes: 60 });
    await user.click(within(dialog).getByRole('button', { name: 'Copy' }));
    expect(writeText).toHaveBeenCalledWith('ABCD-EFGH-JKLM');
    expect(within(dialog).getByRole('button', { name: 'Copied' })).toBeTruthy();
    // Shown once: closing and reopening asks for a new code.
    const [, footerClose] = within(dialog).getAllByRole('button', { name: 'Close' });
    await user.click(footerClose ?? dialog);
    await user.click(screen.getByRole('button', { name: 'New enrolment code' }));
    expect(within(await screen.findByTestId('enrolment-code')).queryByTestId('enrolment-code-value')).toBeNull();
    await user.keyboard('{Escape}');

    await user.click(screen.getByRole('button', { name: (name) => plain(name) === 'Revoke Control room 1' }));
    const confirm = await screen.findByTestId('confirm-dialog');
    expect(confirm.textContent).toContain('sessions are signed out');
    expect(revoked).toBeUndefined();
    await user.click(within(confirm).getByRole('button', { name: 'Revoke' }));
    await waitFor(() => {
      expect(revoked).toBe('w1');
    });
    await waitFor(() => {
      expect(screen.getByTestId('state-w1').textContent).toBe('Revoked');
    });
  });

  it('UIF-U-121 actions hidden without admin.workstations.manage', async () => {
    await renderConfig({
      registry: true,
      permissions: ['admin.workstations.view'],
      initialEntries: ['/config/workstations'],
      routes: { 'GET /api/v1/workstations': () => workstations },
    });
    const table = await screen.findByTestId('workstations');
    await within(table).findByText('Control room 1');
    expect(screen.queryByRole('button', { name: 'New enrolment code' })).toBeNull();
    expect(within(table).queryByRole('button')).toBeNull();
    expect(within(table).queryByRole('columnheader', { name: 'Actions' })).toBeNull();
  });
});
