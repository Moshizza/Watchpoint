import { act, cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderUsers, user, usersData } from './test-support/users.tsx';
import type { DriftRecord, SessionRecord } from './users/usersApi.ts';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

const drift = (userId: string, status: string, extra: Partial<DriftRecord> = {}): DriftRecord => ({
  user: userId,
  status,
  template: 'tpl',
  lastOperation: 'op-1',
  manualAdditions: 2,
  missingFromTemplate: 1,
  changedFromTemplate: 0,
  ...extra,
});

const session = (id: string, userId: string, extra: Partial<SessionRecord> = {}): SessionRecord => ({
  id,
  userId,
  clientKind: 'desktop',
  clientInstanceId: `ci-${id}`,
  workstationId: 'w-1',
  workstationName: 'Control room 1',
  workstationVerified: true,
  remoteIp: '10.0.0.5',
  createdAt: '2026-12-19T08:00:00Z',
  lastActivityAt: '2026-12-19T09:00:00Z',
  expiresAt: '2026-12-26T08:00:00Z',
  side: 'operation',
  ...extra,
});

const rows = () =>
  within(screen.getByTestId('users-grid'))
    .getAllByRole('row')
    .slice(1)
    .map((row) => row.getAttribute('data-testid'));

describe('users grid', () => {
  const people = [
    ...usersData,
    user('u4', 'Carla Expired', {
      validUntil: '2026-01-01T00:00:00Z',
      enabled: false,
      mfa: 'required',
      mfaEnrolled: true,
    }),
  ];

  it('UIF-U-091 users grid columns, filters, drift badge with re-apply', async () => {
    const h = await renderUsers({
      users: people,
      initialEntries: ['/config/users'],
      drift: [
        drift('u2', 'TemplateChanged'),
        drift('u3', 'InSync'),
        drift('user-1', 'NotFromTemplate', { template: null, lastOperation: null }),
      ],
      routes: {
        'POST /api/v1/rights-copy/operations/{id}/reapply-preview': () => ({
          previewId: 'p-re',
          totalAdded: 1,
          totalRemoved: 0,
          totalChanged: 0,
          warnings: [],
          targets: [],
        }),
      },
    });
    const grid = await screen.findByTestId('users-grid');
    await within(grid).findByText('Alice Martin');
    const headers = within(grid)
      .getAllByRole('columnheader')
      .map((header) => header.textContent);
    expect(headers.slice(1)).toEqual([
      'Name',
      'Login',
      'Kind',
      'Groups',
      'Enabled',
      'Validity',
      'Last sign-in',
      'MFA',
      'Template',
    ]);
    const alice = screen.getByTestId('user-u2');
    expect(within(alice).getByText('Operators')).toBeTruthy();
    expect(within(alice).getByRole('link', { name: 'Alice Martin' }).getAttribute('href')).toBe('/config/users/u2');
    expect(plain(screen.getByTestId('validity-u4').textContent)).toMatch(/^Expired /);
    expect(within(screen.getByTestId('user-u4')).getByText('Required ✓')).toBeTruthy();
    expect(within(screen.getByTestId('user-tpl')).getByText('Never')).toBeTruthy();

    // Drift badge: status, tooltip, re-apply for a drifted user only.
    const badge = await screen.findByTestId('drift-u2');
    expect(badge.getAttribute('data-status')).toBe('TemplateChanged');
    expect(plain(within(badge).getByText('Template changed').closest('[title]')?.getAttribute('title'))).toBe(
      plain(within(badge).getByText(/From template/).textContent),
    );
    expect(plain(within(badge).getByText(/From template/).textContent)).toBe(
      'From template Operator template: 2 added manually, 1 missing, 0 changed',
    );
    expect(within(screen.getByTestId('drift-u3')).queryByRole('link')).toBeNull();
    expect(screen.queryByTestId('drift-user-1')).toBeNull();
    expectNoUntranslatedText(document.body);

    // Filters: kind, group, drift status.
    const user1 = userEvent.setup();
    const filters = screen.getByTestId('users-filters');
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Kind' }), 'Template');
    expect(rows()).toEqual(['user-tpl']);
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Kind' }), 'Any');
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Group' }), 'Operators');
    expect(rows()).toEqual(['user-u2', 'user-u3']);
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Template drift' }), 'In sync');
    expect(rows()).toEqual(['user-u3']);
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Group' }), 'Any');
    await user1.selectOptions(within(filters).getByRole('combobox', { name: 'Template drift' }), 'Any');
    await user1.type(within(filters).getByRole('searchbox', { name: 'Search' }), 'carla');
    expect(rows()).toEqual(['user-u4']);
    await user1.clear(within(filters).getByRole('searchbox', { name: 'Search' }));

    // Re-apply: the rights-copy wizard opens on the preview of the template's operation.
    await user1.click(within(screen.getByTestId('drift-u2')).getByRole('link', { name: 'Re-apply' }));
    await screen.findByTestId('copy-preview');
    expect(
      h.server.requests.some((r) => r.url.pathname === '/api/v1/rights-copy/operations/op-1/reapply-preview'),
    ).toBe(true);
  });

  it('UIF-U-092 bulk user actions with confirmation', async () => {
    const h = await renderUsers({
      users: people,
      initialEntries: ['/config/users'],
      sessions: [session('s1', 'u2'), session('s2', 'u2'), session('s3', 'u3')],
      routes: {
        'POST /api/v1/user-groups/{id}/bulk': () => ({ failed: ['u3'] }),
      },
    });
    await within(await screen.findByTestId('users-grid')).findByText('Alice Martin');
    const user1 = userEvent.setup();
    const onSelection = screen.getByRole('button', { name: 'Action on selection…' });
    expect((onSelection as HTMLButtonElement).disabled).toBe(true);
    await user1.click(screen.getByRole('checkbox', { name: named('Select Alice Martin') }));
    await user1.click(screen.getByRole('checkbox', { name: named('Select Bob Durand') }));
    expect(plain(screen.getByTestId('users-selection').textContent)).toBe('2 users selected');

    // Disable: confirmation names the count; nothing is sent before confirming.
    await user1.click(onSelection);
    let dialog = await screen.findByTestId('bulk-dialog');
    expect(plain(within(dialog).getByTestId('bulk-summary').textContent)).toBe('2 users will be disabled.');
    expectNoUntranslatedText(dialog);
    expect(h.server.requests.some((r) => r.method === 'PATCH')).toBe(false);
    await user1.click(within(dialog).getByRole('button', { name: 'Confirm' }));
    expect(plain((await within(dialog).findByTestId('bulk-result')).textContent)).toBe('Done.');
    const patches = h.server.requests.filter((r) => r.method === 'PATCH');
    expect(patches.map((r) => [r.url.pathname, r.body])).toEqual([
      ['/api/v1/users/u2', { enabled: false }],
      ['/api/v1/users/u3', { enabled: false }],
    ]);
    expect(h.ifMatch).toEqual(['"3"', '"3"']);
    await user1.click(within(dialog).getAllByRole('button', { name: 'Close' }).at(-1) as HTMLElement);
    expect(plain(screen.getByTestId('users-selection').textContent)).toBe('No user selected');

    // Sign out on a selection revokes each session of the selected users.
    await user1.click(screen.getByRole('checkbox', { name: named('Select Alice Martin') }));
    await user1.click(screen.getByRole('button', { name: 'Action on selection…' }));
    dialog = await screen.findByTestId('bulk-dialog');
    await user1.selectOptions(within(dialog).getByRole('combobox', { name: 'Action' }), 'Sign out');
    expect(plain(within(dialog).getByTestId('bulk-summary').textContent)).toBe(
      '1 user will be signed out of every session.',
    );
    await user1.click(within(dialog).getByRole('button', { name: 'Confirm' }));
    await within(dialog).findByTestId('bulk-result');
    expect(h.sessions().map((s) => s.id)).toEqual(['s3']);
    await user1.click(within(dialog).getAllByRole('button', { name: 'Close' }).at(-1) as HTMLElement);

    // Group action: through the groups API; failures are listed by name.
    await user1.click(screen.getByRole('button', { name: 'Action on a group…' }));
    dialog = await screen.findByTestId('bulk-dialog');
    expect(
      within(within(dialog).getByRole('combobox', { name: 'Action' }))
        .getAllByRole('option')
        .map((option) => option.textContent),
    ).toEqual(['Disable', 'Extend validity', 'Sign out', 'Force password change', 'Reset MFA']);
    const confirm = within(dialog).getByRole('button', { name: 'Confirm' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await user1.selectOptions(within(dialog).getByRole('combobox', { name: 'Group' }), 'Operators');
    await user1.selectOptions(within(dialog).getByRole('combobox', { name: 'Action' }), 'Force password change');
    expect(plain(within(dialog).getByTestId('bulk-summary').textContent)).toBe(
      '2 users will have to change password at next sign-in.',
    );
    await user1.click(confirm);
    expect(plain((await within(dialog).findByTestId('bulk-result')).textContent)).toBe('Failed for 1 user: Bob Durand');
    expect(h.server.requests.find((r) => r.url.pathname === '/api/v1/user-groups/g1/bulk')?.body).toEqual({
      action: 'forcePasswordChange',
    });
  });

  it('UIF-U-092 no selection or bulk actions without config.users.edit', async () => {
    await renderUsers({ users: people, initialEntries: ['/config/users'], permissions: ['config.users.view'] });
    await within(await screen.findByTestId('users-grid')).findByText('Alice Martin');
    expect(screen.queryByRole('checkbox', { name: named('Select Alice Martin') })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Action on a group…' })).toBeNull();
  });
});

describe('script users', () => {
  it('UIF-U-216 a script user is made with a name and a login, and gets its rights next', async () => {
    const h = await renderUsers({ initialEntries: ['/config/users'] });
    const typing = userEvent.setup();
    await typing.click(await screen.findByRole('button', { name: 'New script user…' }));
    const dialog = within(await screen.findByTestId('new-script-user'));
    const create = dialog.getByRole('button', { name: 'Create' });
    expect(create.hasAttribute('disabled')).toBe(true);
    await typing.type(dialog.getByLabelText('Name'), 'Night robot');
    await typing.type(dialog.getByLabelText('Login'), usersData[0]?.login ?? '');
    await typing.click(create);
    // The service says what is wrong, and what was typed stays.
    expect(plain((await dialog.findByRole('alert')).textContent)).toContain('is already used');
    await typing.clear(dialog.getByLabelText('Login'));
    await typing.type(dialog.getByLabelText('Login'), 'night-robot');
    await typing.click(create);
    expect((await screen.findByTestId('script-chip')).textContent).toBe('Script user');
    expect(h.server.requests.findLast((r) => r.method === 'POST')?.body).toEqual({
      login: 'night-robot',
      displayName: 'Night robot',
      kind: 'script',
      authSource: 'none',
    });
    const tabs = within(screen.getByRole('tablist', { name: 'User sections' })).getAllByRole('tab');
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Identity', 'Groups', 'Rights', 'Audit']);
    expect(tabs[2]?.getAttribute('aria-selected')).toBe('true');
  });

  it('UIF-U-216 the button is only for who may change users and their rights', async () => {
    await renderUsers({
      initialEntries: ['/config/users'],
      permissions: ['config.users.view', 'config.users.edit', 'config.rights.view'],
    });
    await screen.findByRole('button', { name: 'Action on a group…' });
    expect(screen.queryByRole('button', { name: 'New script user…' })).toBeNull();
  });
});

describe('user editor', () => {
  it('UIF-U-093 user editor identity tab; directory users read-only fields', async () => {
    const h = await renderUsers({ initialEntries: ['/config/users/u2'] });
    const tab = await screen.findByTestId('identity-tab');
    expectNoUntranslatedText(tab);
    expect(plain(within(tab).getByTestId('auth-source').textContent).trim()).toBe('Account: Local account');
    expect((within(tab).getByRole('textbox', { name: 'Login' }) as HTMLInputElement).readOnly).toBe(true);
    const save = within(tab).getByRole('button', { name: 'Save' });
    expect((save as HTMLButtonElement).disabled).toBe(true);

    const user1 = userEvent.setup();
    const name = within(tab).getByRole('textbox', { name: 'Name' });
    await user1.clear(name);
    await user1.type(name, 'Alice Martin-Leroy');
    await user1.selectOptions(within(tab).getByRole('combobox', { name: 'Language' }), 'Français');
    await user1.click(within(tab).getByRole('checkbox', { name: 'Valid until' }));
    await user1.click(within(tab).getByRole('checkbox', { name: 'Enabled' }));
    await user1.click(save);
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.method === 'PATCH')).toBe(true);
    });
    const body = h.server.requests.find((r) => r.method === 'PATCH')?.body as Record<string, unknown>;
    expect(body).toMatchObject({ displayName: 'Alice Martin-Leroy', language: 'fr', enabled: false });
    expect(typeof body['validUntil']).toBe('string');
    expect(Object.keys(body).sort()).toEqual(['displayName', 'enabled', 'language', 'validUntil']);
    expect(h.ifMatch).toEqual(['"3"']);
    // Saved: the editor shows the new version with nothing left to save.
    await waitFor(() => {
      expect(screen.getByRole('heading', { name: 'Alice Martin-Leroy' })).toBeTruthy();
    });
  });

  it('UIF-U-093 directory users: identity fields read-only', async () => {
    await renderUsers({
      users: [...usersData, user('d1', 'Dana Directory', { authSource: 'directory', externalProvider: 'corp-ldap' })],
      initialEntries: ['/config/users/d1'],
    });
    const directory = await screen.findByTestId('identity-tab');
    expect(plain(within(directory).getByTestId('auth-source').textContent).trim()).toBe(
      'Account: Directory (LDAP) corp-ldap',
    );
    for (const label of ['Name', 'E-mail', 'Phone', 'Login']) {
      expect((within(directory).getByRole('textbox', { name: label }) as HTMLInputElement).readOnly).toBe(true);
    }
    expect(within(directory).getAllByText('Comes from the directory: change it there.')).toHaveLength(3);
    expect((within(directory).getByRole('checkbox', { name: 'Enabled' }) as HTMLInputElement).disabled).toBe(false);
  });

  it('UIF-U-094 security tab: password reset, MFA reset, client kinds, workstations, session policy', async () => {
    const locked = new Date(Date.now() + 3_600_000).toISOString();
    const h = await renderUsers({
      users: [
        ...usersData.filter((u) => u.id !== 'u2'),
        user('u2', 'Alice Martin', {
          authSource: 'local',
          mfa: 'inherit',
          mfaEnrolled: true,
          allowedClients: ['desktop'],
          allowedWorkstations: [],
          sessionPolicy: { maxConcurrentSessions: 0, idleLockMinutes: 15, maxSessionLengthMinutes: 480 },
        }),
      ],
      permissions: ['config.users.view', 'config.users.edit', 'admin.workstations.view'],
      initialEntries: ['/config/users/u2?tab=security'],
      routes: {
        'GET /api/v1/users/{id}/lockout': () => ({ lockedUntil: locked, recentFailures: 5, lockCount24h: 1 }),
        'GET /api/v1/workstations': () => [
          {
            id: 'w1',
            name: 'Control room 1',
            os: 'Windows',
            osVersion: '11',
            shellVersion: '1.4.0',
            enrolledAt: '2026-12-01T08:00:00Z',
            enrolledBy: 'admin',
            lastSeenAt: null,
            certificateNotAfter: '2099-01-01T00:00:00Z',
            revokedAt: null,
          },
        ],
      },
    });
    const tab = await screen.findByTestId('security-tab');
    const user1 = userEvent.setup();

    // Password reset with "must change".
    await user1.type(within(tab).getByLabelText('New password'), 'N3w-secret!');
    await user1.click(within(tab).getByRole('button', { name: 'Reset password' }));
    await within(tab).findByTestId('password-reset-done');
    expect(h.server.requests.find((r) => r.url.pathname === '/api/v1/users/u2/password')?.body).toEqual({
      password: 'N3w-secret!',
      mustChange: true,
    });

    // Lockout and unlock.
    expect(plain((await within(tab).findByText(/Locked until/)).textContent)).toMatch(/^Locked until /);
    await user1.click(within(tab).getByRole('button', { name: 'Unlock' }));
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/users/u2/unlock')).toBe(true);
    });

    // MFA: status, reset with confirmation.
    expect(within(tab).getByTestId('mfa-status').textContent).toBe('Enrolled');
    await user1.click(within(tab).getByRole('button', { name: 'Reset MFA' }));
    const confirm = await screen.findByTestId('confirm-dialog');
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/users/u2/mfa/reset')).toBe(false);
    await user1.click(within(confirm).getByRole('button', { name: 'Reset MFA' }));
    await within(tab).findByTestId('mfa-reset-done');
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/users/u2/mfa/reset')).toBe(true);

    // Client kinds, workstations, session policy, MFA policy: one PATCH with what changed.
    const clients = within(tab).getByTestId('client-kinds');
    expect((within(clients).getByRole('checkbox', { name: 'Desktop' }) as HTMLInputElement).checked).toBe(true);
    await user1.click(within(clients).getByRole('checkbox', { name: 'Web' }));
    await user1.selectOptions(
      await within(tab).findByRole('listbox', { name: 'Allowed workstations' }),
      'Control room 1',
    );
    const policy = within(tab).getByTestId('session-policy');
    await user1.clear(within(policy).getByRole('spinbutton', { name: 'Concurrent sessions' }));
    await user1.type(within(policy).getByRole('spinbutton', { name: 'Concurrent sessions' }), '2');
    await user1.selectOptions(within(tab).getByRole('combobox', { name: 'MFA policy' }), 'Required');
    expectNoUntranslatedText(tab);
    await user1.click(within(tab).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(h.server.requests.some((r) => r.method === 'PATCH')).toBe(true);
    });
    expect(h.server.requests.find((r) => r.method === 'PATCH')?.body).toEqual({
      allowedClients: ['desktop', 'web'],
      allowedWorkstations: ['w1'],
      sessionPolicy: { maxConcurrentSessions: 2, idleLockMinutes: 15, maxSessionLengthMinutes: 480 },
      mfa: 'required',
    });
  });

  it('UIF-U-215 "never lock the screen" is said on purpose, never by an empty field', async () => {
    const sessionPolicy = { maxConcurrentSessions: 0, idleLockMinutes: 15, maxSessionLengthMinutes: 480 };
    const h = await renderUsers({
      users: [...usersData.filter((u) => u.id !== 'u2'), user('u2', 'Wall', { authSource: 'local', sessionPolicy })],
      initialEntries: ['/config/users/u2?tab=security'],
      routes: {
        'GET /api/v1/users/{id}/lockout': () => ({ lockedUntil: null, recentFailures: 0, lockCount24h: 0 }),
        'PATCH /api/v1/users/{id}': ({ body }) => {
          const wanted = (body as { sessionPolicy: typeof sessionPolicy }).sessionPolicy;
          return (wanted.idleLockMinutes as number | null) === null
            ? problem(400, 'common.validation.failed')
            : user('u2', 'Wall', { authSource: 'local', sessionPolicy: wanted });
        },
      },
    });
    const saved = () =>
      h.server.requests
        .filter((r) => r.method === 'PATCH')
        .map((r) => (r.body as { sessionPolicy: { idleLockMinutes: unknown } }).sessionPolicy.idleLockMinutes);
    const user1 = userEvent.setup();
    await screen.findByTestId('security-tab');
    // A save draws the tab again.
    const minutes = () => screen.getByRole<HTMLInputElement>('spinbutton', { name: 'Idle lock (minutes)' });
    const never = () => screen.getByRole<HTMLInputElement>('checkbox', { name: 'Never lock the screen' });
    await user1.clear(minutes());
    await user1.type(minutes(), '0');
    expect([minutes().value, never().checked]).toEqual(['', false]);
    await user1.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(saved()).toEqual([null]);
    });
    // The node refuses it, and the person goes on where they were.
    await screen.findByText('Some values are not valid.');

    await user1.click(never());
    await user1.click(never());
    expect([minutes().value, minutes().disabled]).toEqual(['15', false]);
    await user1.click(never());
    expect([minutes().value, minutes().disabled]).toEqual(['', true]);
    screen.getByText(/^For displays nobody touches/);
    await user1.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(saved()).toEqual([null, 0]);
    });
  });

  it('UIF-U-094 directory users have no local password to reset', async () => {
    await renderUsers({
      users: [...usersData, user('d1', 'Dana Directory', { authSource: 'directory' })],
      initialEntries: ['/config/users/d1?tab=security'],
    });
    const tab = await screen.findByTestId('security-tab');
    expect(
      within(tab).getByText(
        'This account signs in through its directory or identity provider: it has no local password.',
      ),
    ).toBeTruthy();
    expect(within(tab).queryByLabelText('New password')).toBeNull();
  });

  it('UIF-U-095 template users: chip, no security tab', async () => {
    await renderUsers({ initialEntries: ['/config/users/tpl?tab=security'] });
    expect((await screen.findByTestId('template-chip')).textContent).toBe('Template');
    const tabs = within(screen.getByRole('tablist', { name: 'User sections' }))
      .getAllByRole('tab')
      .map((tab) => tab.textContent);
    expect(tabs).toEqual(['Identity', 'Groups', 'Rights', 'Sessions', 'Audit']);
    // The security tab asked for falls back to identity.
    expect(await screen.findByTestId('identity-tab')).toBeTruthy();
    expect(screen.queryByTestId('security-tab')).toBeNull();
  });

  it('UIF-U-095 a person has a security tab and no template chip', async () => {
    await renderUsers({ initialEntries: ['/config/users/u2'] });
    await screen.findByTestId('identity-tab');
    expect(screen.queryByTestId('template-chip')).toBeNull();
    await userEvent.setup().click(screen.getByRole('tab', { name: 'Security' }));
    expect(await screen.findByTestId('security-tab')).toBeTruthy();
  });
});

describe('sessions', () => {
  const sessions = [
    session('s1', 'u2'),
    session('s2', 'u3', {
      clientKind: 'web',
      workstationId: null,
      workstationName: null,
      workstationVerified: false,
      side: 'configuration',
    }),
  ];

  it('UIF-U-128 sessions show the enrolled name, or the name the computer gave as not verified', async () => {
    await renderUsers({
      permissions: ['admin.sessions.view', 'config.users.view'],
      initialEntries: ['/config/sessions'],
      sessions: [
        session('s1', 'u2'),
        session('s2', 'u3', { workstationId: null, workstationName: 'Control room 1', workstationVerified: false }),
      ],
    });
    const cell = (id: string) => screen.getByTestId(`session-${id}`).querySelector('bdi')?.textContent;
    await screen.findByTestId('session-s2');
    expect(cell('s1')).toBe('Control room 1');
    expect(cell('s2')?.replace(/[\u2068\u2069]/g, '')).toBe('Control room 1 (not verified)');
  });

  it('UIF-U-114 sessions grid live and sign out with permission', async () => {
    vi.useFakeTimers({
      shouldAdvanceTime: true,
      toFake: ['setInterval', 'clearInterval', 'setTimeout', 'clearTimeout'],
    });
    const h = await renderUsers({
      permissions: ['admin.sessions.view', 'admin.sessions.manage', 'config.users.view'],
      initialEntries: ['/config/sessions'],
      sessions,
    });
    const grid = await screen.findByTestId('sessions-grid');
    await within(grid).findByText('Alice Martin');
    const s2 = screen.getByTestId('session-s2');
    expect(within(s2).getByText('Web')).toBeTruthy();
    expect(within(s2).getByText('Configuration')).toBeTruthy();
    expect(within(screen.getByTestId('session-s1')).getByText('10.0.0.5')).toBeTruthy();
    expect(within(screen.getByTestId('session-s1')).getByRole('link', { name: 'Alice Martin' })).toBeTruthy();
    expectNoUntranslatedText(document.body);
    const listed = () =>
      h.server.requests.filter((r) => r.url.pathname === '/api/v1/sessions' && r.url.searchParams.get('all') === 'true')
        .length;
    const before = listed();

    // Live: the list refreshes on its own.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(16_000);
    });
    expect(listed()).toBeGreaterThan(before);

    // Single sign out needs a reason, which goes to the server.
    const user1 = userEvent.setup({ advanceTimers: (ms) => vi.advanceTimersByTime(ms) });
    await user1.click(
      within(screen.getByTestId('session-s1')).getByRole('button', { name: named('Sign out Alice Martin') }),
    );
    const dialog = await screen.findByTestId('sign-out-dialog');
    const confirm = within(dialog).getByRole('button', { name: 'Sign out' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await user1.type(within(dialog).getByRole('textbox', { name: 'Reason (audited)' }), 'Shift ended');
    await user1.click(confirm);
    await waitFor(() => {
      expect(screen.queryByTestId('session-s1')).toBeNull();
    });
    const deleted = h.server.requests.find((r) => r.method === 'DELETE');
    expect(deleted?.url.pathname).toBe('/api/v1/sessions/s1');
    expect(deleted?.url.searchParams.get('reason')).toBe('Shift ended');

    // Bulk: select, then sign out every selected session at once.
    await user1.click(screen.getByRole('checkbox', { name: named('Select the session of Bob Durand') }));
    await user1.click(screen.getByRole('button', { name: 'Sign out 1 session' }));
    const bulk = await screen.findByTestId('sign-out-dialog');
    await user1.type(within(bulk).getByRole('textbox', { name: 'Reason (audited)' }), 'Audit');
    await user1.click(within(bulk).getByRole('button', { name: 'Sign out' }));
    await waitFor(() => {
      expect(screen.queryByTestId('sessions-grid')).toBeNull();
    });
    expect(screen.getByText('There is no active session.')).toBeTruthy();
  });

  it('UIF-U-128 sessions show the enrolled name, or the name the computer gave as not verified', async () => {
    await renderUsers({
      permissions: ['admin.sessions.view', 'config.users.view'],
      initialEntries: ['/config/sessions'],
      sessions: [
        session('s1', 'u2'),
        session('s2', 'u3', { workstationId: null, workstationName: 'Control room 1', workstationVerified: false }),
      ],
    });
    const cell = (id: string) => screen.getByTestId(`session-${id}`).querySelector('bdi')?.textContent;
    await screen.findByTestId('session-s2');
    expect(cell('s1')).toBe('Control room 1');
    expect(cell('s2')?.replace(/[\u2068\u2069]/g, '')).toBe('Control room 1 (not verified)');
  });

  it('UIF-U-114 sessions grid without admin.sessions.manage has no sign out', async () => {
    await renderUsers({
      permissions: ['admin.sessions.view', 'config.users.view'],
      initialEntries: ['/config/sessions'],
      sessions,
    });
    await within(await screen.findByTestId('sessions-grid')).findByText('Alice Martin');
    expect(screen.queryByRole('button', { name: /Sign out/ })).toBeNull();
    expect(screen.queryByRole('checkbox')).toBeNull();
  });

  it('UIF-U-114 the user editor lists that user’s sessions', async () => {
    const h = await renderUsers({
      permissions: ['config.users.view', 'admin.sessions.view'],
      initialEntries: ['/config/users/u3?tab=sessions'],
      sessions,
    });
    const grid = await screen.findByTestId('sessions-grid');
    await within(grid).findByText('Bob Durand');
    expect(within(grid).queryByText('Alice Martin')).toBeNull();
    expect(
      h.server.requests.some((r) => r.url.pathname === '/api/v1/sessions' && r.url.searchParams.get('user') === 'u3'),
    ).toBe(true);
  });
});

describe('administrators and break-glass (U8, IDN §3)', () => {
  const people = [
    ...usersData,
    user('u8', 'Dana Admin', { administrator: true, authSource: 'local' }),
    user('bg', 'Break Glass', { kind: 'breakGlass', administrator: true, authSource: 'local' }),
  ];
  const lockout = () => ({
    lockedUntil: new Date(Date.now() + 3_600_000).toISOString(),
    recentFailures: 5,
    lockCount24h: 1,
  });

  it('UIF-U-094 a non-administrator editor sees an administrator and break-glass read-only, with the reason', async () => {
    for (const id of ['u8', 'bg']) {
      const h = await renderUsers({
        users: people,
        administrator: false,
        initialEntries: [`/config/users/${id}`],
        routes: { 'GET /api/v1/users/{id}/lockout': lockout },
      });
      const identity = await screen.findByTestId('identity-tab');
      expect(plain(within(identity).getByTestId('admin-only').textContent)).toBe(
        'Only an administrator can change an administrator or the break-glass account.',
      );
      expect((within(identity).getByRole('textbox', { name: 'Name' }) as HTMLInputElement).readOnly).toBe(true);
      expect(within(identity).queryByRole('button', { name: 'Save' })).toBeNull();

      const user1 = userEvent.setup();
      await user1.click(screen.getByRole('tab', { name: 'Security' }));
      const security = await screen.findByTestId('security-tab');
      within(security).getByTestId('admin-only');
      expect(within(security).queryByRole('button', { name: 'Reset password' })).toBeNull();
      expect(within(security).queryByRole('button', { name: 'Reset MFA' })).toBeNull();
      expect(within(security).queryByRole('button', { name: 'Unlock' })).toBeNull();
      expect((within(security).getByTestId('session-policy') as HTMLFieldSetElement).disabled).toBe(true);
      expect(h.server.requests.some((r) => r.method !== 'GET' && r.url.pathname.startsWith('/api/v1/users'))).toBe(
        false,
      );
      cleanup();
    }
  });

  it('UIF-U-094 a non-administrator editor manages a normal user but not password reset, MFA reset or unlock, which need an administrator', async () => {
    await renderUsers({
      users: people,
      administrator: false,
      initialEntries: ['/config/users/u2?tab=security'],
      routes: { 'GET /api/v1/users/{id}/lockout': lockout },
    });
    const security = await screen.findByTestId('security-tab');
    expect(within(security).queryByRole('button', { name: 'Reset password' })).toBeNull();
    expect(within(security).getByTestId('password-admin-only').textContent).toBe(
      "Only an administrator sets another user's password.",
    );
    expect(within(security).queryByTestId('admin-only')).toBeNull();
    expect(within(security).queryByRole('button', { name: 'Reset MFA' })).toBeNull();
    expect(within(security).queryByRole('button', { name: 'Unlock' })).toBeNull();
    expect((within(security).getByTestId('session-policy') as HTMLFieldSetElement).disabled).toBe(false);
  });

  it('UIF-U-094 an administrator keeps every action on an administrator', async () => {
    await renderUsers({
      users: people,
      initialEntries: ['/config/users/u8?tab=security'],
      routes: { 'GET /api/v1/users/{id}/lockout': lockout },
    });
    const security = await screen.findByTestId('security-tab');
    expect(within(security).queryByTestId('admin-only')).toBeNull();
    within(security).getByRole('button', { name: 'Reset password' });
    within(security).getByRole('button', { name: 'Reset MFA' });
    await within(security).findByRole('button', { name: 'Unlock' });
  });

  it('UIF-U-092 a non-administrator bulk action leaves administrators and break-glass out and offers no MFA reset', async () => {
    const h = await renderUsers({ users: people, administrator: false, initialEntries: ['/config/users'] });
    await within(await screen.findByTestId('users-grid')).findByText('Alice Martin');
    const user1 = userEvent.setup();
    for (const name of ['Alice Martin', 'Dana Admin', 'Break Glass']) {
      await user1.click(screen.getByRole('checkbox', { name: named(`Select ${name}`) }));
    }
    await user1.click(screen.getByRole('button', { name: 'Action on selection…' }));
    const dialog = await screen.findByTestId('bulk-dialog');
    expectNoUntranslatedText(dialog);
    expect(plain(within(dialog).getByTestId('bulk-skipped').textContent)).toBe(
      '2 administrator or break-glass accounts are left out: only an administrator can change them.',
    );
    expect(
      within(within(dialog).getByRole('combobox', { name: 'Action' }))
        .getAllByRole('option')
        .map((option) => option.textContent),
    ).toEqual(['Disable', 'Extend validity', 'Sign out']);
    expect(plain(within(dialog).getByTestId('bulk-summary').textContent)).toBe('1 user will be disabled.');
    await user1.click(within(dialog).getByRole('button', { name: 'Confirm' }));
    await within(dialog).findByTestId('bulk-result');
    expect(h.server.requests.filter((r) => r.method === 'PATCH').map((r) => r.url.pathname)).toEqual([
      '/api/v1/users/u2',
    ]);
  });
});
