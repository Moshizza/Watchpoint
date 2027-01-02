import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, type Handler } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AuditEntry, MaintenancePeriod, WorkstationRecord } from './system/systemApi.ts';
import { renderConfig } from './test-support/fixtures.tsx';
import { groupsData, usersData } from './test-support/users.tsx';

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

describe('maintenance', () => {
  const impact = {
    operationSessionsToClose: 3,
    usersLockedOut: [
      { userId: 'u2', displayName: 'Alice Martin' },
      { userId: 'u3', displayName: 'Bob Durand' },
    ],
    usersKeepingAccess: [{ userId: 'user-1', displayName: 'Administrator' }],
    devicesAffected: 120,
    openAlarmsAffected: 4,
    stillRunning: ['maintenance.stillRunning.alarms', 'maintenance.stillRunning.events'],
    confirmationToken: 'token-1',
  };
  const period = (extra: Partial<MaintenancePeriod> = {}): MaintenancePeriod => ({
    id: 'm1',
    wholeSite: true,
    locations: null,
    reason: 'Server upgrade',
    startedBy: 'user-1',
    startedAt: '2026-12-19T08:00:00Z',
    expectedEnd: '2099-01-01T12:00:00Z',
    autoEnd: true,
    notifications: 'Continue',
    pauseNonSafetyAutomations: false,
    notifyGroup: null,
    endedAt: null,
    endedBy: null,
    endReason: null,
    version: 3,
    ...extra,
  });
  const render = (routes: Record<string, Handler> = {}) =>
    renderConfig({
      registry: true,
      permissions: ['config.maintenance'],
      initialEntries: ['/config'],
      routes: {
        'GET /api/v1/maintenance': () => ({ items: [] }),
        'GET /api/v1/user-groups': () => ({ items: groupsData, nextCursor: null }),
        'POST /api/v1/maintenance/impact': () => impact,
        'POST /api/v1/maintenance': ({ body }) => json({ ...period(), ...(body as object) }, 201),
        ...routes,
      },
    });
  const openDialog = async (user: ReturnType<typeof userEvent.setup>) => {
    await user.click(await screen.findByTestId('maintenance-button'));
    return screen.findByTestId('maintenance-dialog');
  };
  /** The expected end's input value read as a UTC instant (the signed-in user's time zone is UTC). */
  const endValue = (dialog: HTMLElement) =>
    new Date(`${(within(dialog).getByTestId('datetime-native-input') as HTMLInputElement).value}:00Z`).getTime();

  it('UIF-U-115 maintenance dialog validation and quick end choices', async () => {
    const h = await render();
    const user = userEvent.setup();
    const dialog = await openDialog(user);
    expectNoUntranslatedText(dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Show impact' }));
    expect(within(dialog).getByTestId('problem-reason').textContent).toBe('Give a reason of at least 5 characters.');
    await user.type(within(dialog).getByRole('textbox', { name: 'Reason' }), 'abc');
    expect(within(dialog).getByTestId('problem-reason')).toBeTruthy();
    await user.type(within(dialog).getByRole('textbox', { name: 'Reason' }), 'de upgrade');
    expect(within(dialog).queryByTestId('problem-reason')).toBeNull();

    // Quick choices: +1 h and +4 h from now, end of day at 23:59 in the user's time zone.
    await user.click(within(dialog).getByRole('button', { name: '+4 h' }));
    expect(Math.abs(endValue(dialog) - (Date.now() + 4 * 3_600_000))).toBeLessThan(120_000);
    await user.click(within(dialog).getByRole('button', { name: '+1 h' }));
    expect(Math.abs(endValue(dialog) - (Date.now() + 3_600_000))).toBeLessThan(120_000);
    await user.click(within(dialog).getByRole('button', { name: 'End of day' }));
    expect((within(dialog).getByTestId('datetime-native-input') as HTMLInputElement).value).toMatch(/T23:59$/);

    // An end within 5 minutes or beyond 30 days is refused.
    const local = (ms: number) => new Date(ms).toISOString().slice(0, 16);
    fireEvent.change(within(dialog).getByTestId('datetime-native-input'), {
      target: { value: local(Date.now() + 2 * 60_000) },
    });
    expect(within(dialog).getByTestId('problem-expectedEnd').textContent).toBe(
      'The expected end must be more than 5 minutes from now.',
    );
    fireEvent.change(within(dialog).getByTestId('datetime-native-input'), {
      target: { value: local(Date.now() + 31 * 24 * 3_600_000) },
    });
    expect(within(dialog).getByTestId('problem-expectedEnd').textContent).toBe(
      'The expected end must be at most 30 days from now.',
    );
    await user.click(within(dialog).getByRole('button', { name: '+1 h' }));
    expect(within(dialog).queryByTestId('problem-expectedEnd')).toBeNull();

    // Some locations: at least one is needed.
    await user.click(within(dialog).getByRole('radio', { name: 'Some locations' }));
    expect(within(dialog).getByTestId('problem-scope').textContent).toBe('Choose at least one location.');
    await user.click(within(dialog).getByRole('button', { name: 'Show impact' }));
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/maintenance/impact')).toBe(false);
  });

  it('UIF-U-116 maintenance impact step and confirmation checkbox required', async () => {
    const h = await render();
    const user = userEvent.setup();
    const dialog = await openDialog(user);
    await user.type(within(dialog).getByRole('textbox', { name: 'Reason' }), 'Server upgrade');
    await user.selectOptions(within(dialog).getByRole('combobox', { name: 'Notifications' }), 'Critical only');
    await user.click(within(dialog).getByRole('checkbox', { name: 'Pause non-safety automations' }));
    await user.selectOptions(await within(dialog).findByRole('combobox', { name: 'Notify group' }), 'Operators');
    await user.click(within(dialog).getByRole('button', { name: 'Show impact' }));

    const step = await within(dialog).findByTestId('maintenance-impact');
    expect(h.server.requests.find((r) => r.url.pathname === '/api/v1/maintenance/impact')?.body).toEqual({
      scope: { wholeSite: true },
    });
    expect(plain(within(step).getByTestId('impact-sessions').textContent)).toBe('3 operation sessions will be closed');
    expect(plain(within(step).getByTestId('impact-devices').textContent)).toBe('120 devices affected');
    expect(plain(within(step).getByTestId('impact-alarms').textContent)).toBe('4 open alarms affected');
    expect(within(step).getByTestId('impact-locked-out').textContent).toBe('Alice MartinBob Durand');
    expect(within(step).getByTestId('impact-keeping-access').textContent).toBe('Administrator');
    expect(within(step).getByTestId('impact-still-running').textContent).toBe(
      'Alarm processing and safety alarmsEvent recording',
    );
    expectNoUntranslatedText(dialog);

    const startButton = within(dialog).getByRole('button', { name: 'Start maintenance' });
    expect((startButton as HTMLButtonElement).disabled).toBe(true);
    const confirm = within(step).getByRole('checkbox', { name: /operators will be signed out/ });
    expect(plain(confirm.closest('label')?.textContent)).toBe('I understand that 2 operators will be signed out');
    await user.click(confirm);
    expect((startButton as HTMLButtonElement).disabled).toBe(false);
    await user.click(startButton);
    await waitFor(() => {
      expect(screen.queryByTestId('maintenance-dialog')).toBeNull();
    });
    const started = h.server.requests.find((r) => r.method === 'POST' && r.url.pathname === '/api/v1/maintenance');
    expect(started?.body).toMatchObject({
      scope: { wholeSite: true },
      reason: 'Server upgrade',
      autoEnd: true,
      notifications: 'criticalOnly',
      pauseNonSafetyAutomations: true,
      notifyGroup: 'g1',
      impactConfirmationToken: 'token-1',
    });
    const sentEnd = new Date((started?.body as { expectedEnd: string }).expectedEnd).getTime();
    expect(Math.abs(sentEnd - (Date.now() + 3_600_000))).toBeLessThan(120_000);
  });

  it('UIF-U-117 maintenance banner extend/end', async () => {
    // Two hours from now, on a whole minute: +4 h stays within the 30-day bound.
    const end = new Date(Math.floor((Date.now() + 2 * 3_600_000) / 60_000) * 60_000);
    let active: MaintenancePeriod[] = [period({ expectedEnd: end.toISOString() })];
    let ifMatch: string | null = null;
    const h = await render({
      'GET /api/v1/maintenance': () => ({ items: active }),
      'PATCH /api/v1/maintenance/{id}': ({ request, body }) => {
        ifMatch = request.headers.get('If-Match');
        const extended = period({ ...(body as object), version: 4 });
        active = [extended];
        return extended;
      },
      'POST /api/v1/maintenance/{id}/end': () => {
        const ended = period({ endedAt: '2026-12-19T10:00:00Z' });
        active = [];
        return ended;
      },
    });
    const banner = await screen.findByTestId('maintenance-banner');
    expect(plain(banner.textContent)).toContain('Maintenance in progress (Whole site) until');
    expect(plain(banner.textContent)).toContain('Server upgrade');
    expectNoUntranslatedText(banner);

    const user = userEvent.setup();
    await user.click(within(banner).getByRole('button', { name: 'Extend' }));
    const extend = await screen.findByTestId('maintenance-extend');
    // Quick choices extend from the current expected end.
    await user.click(within(extend).getByRole('button', { name: '+4 h' }));
    await user.click(within(extend).getByRole('button', { name: 'Extend' }));
    await waitFor(() => {
      expect(screen.queryByTestId('maintenance-extend')).toBeNull();
    });
    expect(ifMatch).toBe('"3"');
    const patch = h.server.requests.find((r) => r.method === 'PATCH');
    expect(patch?.body).toEqual({ expectedEnd: new Date(end.getTime() + 4 * 3_600_000).toISOString() });

    await user.click(
      within(await screen.findByTestId('maintenance-banner')).getByRole('button', { name: 'End maintenance' }),
    );
    const confirm = await screen.findByTestId('confirm-dialog');
    await user.click(within(confirm).getByRole('button', { name: 'End maintenance' }));
    await waitFor(() => {
      expect(screen.queryByTestId('maintenance-banner')).toBeNull();
    });
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/maintenance/m1/end')).toBe(true);
  });

  it('UIF-U-117 no maintenance button or banner without config.maintenance', async () => {
    const h = await renderConfig({
      registry: true,
      permissions: ['config.registry.view'],
      initialEntries: ['/config'],
    });
    await screen.findByTestId('side-switch');
    expect(screen.queryByTestId('maintenance-button')).toBeNull();
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/maintenance')).toBe(false);
  });
});

describe('audit', () => {
  const entry = (id: number, extra: Partial<AuditEntry> = {}): AuditEntry => ({
    id,
    chainId: 'main',
    sequence: id,
    occurredAt: '2026-12-19T09:00:00Z',
    recordedAt: '2026-12-19T09:00:00Z',
    action: 'rights.grantsChanged',
    // As the server answers: it has no words of its own.
    actionLabel: extra.action ?? 'rights.grantsChanged',
    outcome: 'success',
    severity: 'sensitive',
    actor: {
      kind: 'user',
      id: 'user-1',
      displayName: 'Administrator',
      client: 'desktop',
      workstation: 'Control room 1',
      ipAddress: '10.0.0.5',
      via: null,
    },
    objects: [{ type: 'user', id: 'u2', label: 'Alice Martin' }],
    reason: 'New role',
    details: null,
    correlationId: null,
    ...extra,
  });
  const entries = [entry(1), entry(2, { action: 'identity.signedIn', outcome: 'denied', severity: 'normal' })];
  const render = (routes: Record<string, Handler> = {}) =>
    renderConfig({
      registry: true,
      permissions: ['admin.audit.view'],
      initialEntries: ['/config/audit'],
      routes: {
        'GET /api/v1/users': () => ({ items: usersData, nextCursor: null }),
        'GET /api/v1/audit': () => ({ items: entries, nextCursor: null }),
        'GET /api/v1/audit/verification': () => ({ items: [], nextCursor: null }),
        // Before `/audit/{id}`: routes match in order.
        'GET /api/v1/audit/export': () =>
          new Response('id,action\r\n1,rights.grantsChanged\r\n', {
            headers: { 'Content-Type': 'text/csv', 'Content-Disposition': 'attachment; filename="audit-20261218.csv"' },
          }),
        'GET /api/v1/audit/{id}': ({ url }) => {
          const id = Number(url.pathname.split('/').pop());
          return id === 1
            ? entry(1, {
                details: {
                  permission: 'alarms.acknowledge',
                  diff: [{ path: '/scope/locations', before: ['l1'], after: ['l1', 'l2'] }],
                },
              })
            : entry(2);
        },
        ...routes,
      },
    });
  const auditRequests = (h: Awaited<ReturnType<typeof render>>) =>
    h.server.requests.filter((r) => r.method === 'GET' && r.url.pathname === '/api/v1/audit');

  it('UIF-U-126 the audit log sorts by time on the server; the other columns have no sorting', async () => {
    const h = await render();
    const grid = await screen.findByTestId('audit-grid');
    await within(grid).findByText('Rights changed');
    const user = userEvent.setup();
    expect(auditRequests(h)[0]?.url.searchParams.has('sort')).toBe(false);
    // The time is the one sortable column.
    const headers = within(grid).getAllByRole('columnheader');
    expect(headers.map((header) => within(header).queryByRole('button') !== null)).toEqual([
      true,
      false,
      false,
      false,
      false,
      false,
    ]);
    const time = within(headers[0] as HTMLElement).getByRole('button');
    for (const sort of ['asc', 'desc']) {
      await user.click(time);
      await waitFor(() => {
        expect(auditRequests(h).at(-1)?.url.searchParams.get('sort')).toBe(sort);
      });
    }
    // The export is in the order shown.
    await user.click(screen.getByRole('button', { name: 'Export CSV' }));
    await waitFor(() => {
      const exported = h.server.requests.find((r) => r.url.pathname === '/api/v1/audit/export');
      expect(exported?.url.searchParams.get('sort')).toBe('desc');
    });
  });

  it('UIF-U-260 the filter has every action by its name, also one whose name has several parts', async () => {
    const h = await render();
    await screen.findByTestId('audit-grid');
    const user = userEvent.setup();
    const filters = screen.getByTestId('audit-filters');
    await user.click(within(filters).getByText('Actions'));
    expectNoUntranslatedText(filters);
    await user.click(within(filters).getByRole('checkbox', { name: 'Contact created' }));
    await user.click(within(filters).getByRole('button', { name: 'Search' }));
    await waitFor(() => {
      expect(auditRequests(h).at(-1)?.url.searchParams.getAll('action')).toEqual(['notifications.contact.created']);
    });
  });

  it('UIF-U-118 audit viewer filters → query params; detail drawer; diff rendering', async () => {
    const h = await render();
    const grid = await screen.findByTestId('audit-grid');
    await within(grid).findByText('Rights changed');
    expect(within(grid).getByText('Signed in')).toBeTruthy();
    expectNoUntranslatedText(document.body);
    const first = auditRequests(h)[0]?.url.searchParams;
    // The default range is the last 24 hours.
    const from = new Date(first?.get('from') ?? '').getTime();
    const to = new Date(first?.get('to') ?? '').getTime();
    expect(to - from).toBe(24 * 3_600_000);

    const user = userEvent.setup();
    const filters = screen.getByTestId('audit-filters');
    await user.selectOptions(await within(filters).findByRole('listbox', { name: 'Actor' }), ['Alice Martin']);
    await user.click(within(filters).getByText('Actions'));
    await user.click(within(filters).getByRole('checkbox', { name: 'Rights' }));
    expect((within(filters).getByRole('checkbox', { name: 'Rights changed' }) as HTMLInputElement).disabled).toBe(true);
    await user.click(within(filters).getByRole('checkbox', { name: 'Signed in' }));
    await user.type(within(filters).getByRole('textbox', { name: 'Object type' }), 'user');
    await user.type(within(filters).getByRole('textbox', { name: 'Object id' }), 'u2');
    await user.selectOptions(within(filters).getByRole('combobox', { name: 'Outcome' }), 'Denied');
    await user.selectOptions(within(filters).getByRole('combobox', { name: 'Minimum severity' }), 'Sensitive');
    await user.type(within(filters).getByRole('textbox', { name: 'Text' }), 'role');
    await user.type(within(filters).getByRole('textbox', { name: 'Correlation id' }), 'c-1');
    await user.click(within(filters).getByRole('button', { name: 'Search' }));
    await waitFor(() => {
      expect(auditRequests(h).length).toBeGreaterThan(1);
    });
    const params = auditRequests(h).at(-1)?.url.searchParams;
    expect(params?.getAll('actor')).toEqual(['u2']);
    expect(params?.getAll('action')).toEqual(['rights', 'identity.signedIn']);
    expect(params?.get('objectType')).toBe('user');
    expect(params?.get('objectId')).toBe('u2');
    expect(params?.get('outcome')).toBe('denied');
    expect(params?.get('minSeverity')).toBe('sensitive');
    expect(params?.get('text')).toBe('role');
    expect(params?.get('correlationId')).toBe('c-1');
    expect(params?.get('from')).toBe(first?.get('from'));

    // Detail drawer: actor, objects with links, reason, details as a tree, the diff with the field diff.
    await user.click(within(grid).getByTestId('audit-1'));
    const detail = await screen.findByTestId('audit-detail');
    expect(plain(within(detail).getByTestId('audit-actor').textContent)).toBe(
      'Administrator · desktop · Control room 1 · 10.0.0.5',
    );
    expect(within(detail).getByRole('link', { name: 'Alice Martin' }).getAttribute('href')).toBe('/config/users/u2');
    expect(within(detail).getByTestId('audit-reason').textContent).toBe('New role');
    const diff = await within(detail).findByTestId('field-diff');
    expect(within(diff).getByText('Scope › locations')).toBeTruthy();
    expect(within(diff).getByText('["l1","l2"]')).toBeTruthy();
    expect(within(detail).getByTestId('json-tree').textContent).toContain('"alarms.acknowledge"');
    expectNoUntranslatedText(detail);
    await user.click(within(detail).getByRole('button', { name: 'Close' }));
    expect(screen.queryByTestId('audit-detail')).toBeNull();
  });

  it('UIF-U-159 audited objects have their names; one that is gone says so and leads nowhere', async () => {
    const objects = [
      { type: 'registry.device', id: 'd1', label: 'Lobby door', deleted: false },
      { type: 'registry.location', id: 'l1', label: 'Annex', deleted: true },
      { type: 'alarms.rule', id: 'r1', label: null, deleted: false },
    ];
    await render({
      'GET /api/v1/audit': () => ({ items: [entry(2, { objects })], nextCursor: null }),
      'GET /api/v1/audit/{id}': () => entry(2, { objects }),
    });
    const grid = await screen.findByTestId('audit-grid');
    expect(plain((await within(grid).findByText(/Lobby door/)).textContent)).toBe('Lobby door, Annex (deleted), r1');

    await userEvent.setup().click(within(grid).getByTestId('audit-2'));
    const list = await screen.findByTestId('audit-objects');
    expect(plain(list.textContent)).toContain('registry.location: Annex (deleted)');
    expect(within(list).getAllByRole('link')).toHaveLength(1);
    expect(within(list).getByRole('link', { name: 'Lobby door' }).getAttribute('href')).toBe('/config/devices/d1');
  });

  it('UIF-U-119 audit verification chip and verify now job', async () => {
    let verified = false;
    const report = (valid: boolean) => ({
      chainId: 'main',
      from: 1,
      to: 2,
      recordsChecked: 2,
      valid,
      issues: valid ? [] : [{ kind: 'hashMismatch', sequence: 2, message: 'hash mismatch' }],
      at: '2026-12-19T09:30:00Z',
    });
    const h = await render({
      'GET /api/v1/audit/verification': () => ({
        items: [report(true), ...(verified ? [report(false)] : [])],
        nextCursor: null,
      }),
      'POST /api/v1/audit/verification': () =>
        json({ jobId: 'j1', kind: 'audit.verification', status: 'running', progress: 0 }, 202),
      'GET /api/v1/jobs/{id}': () => {
        verified = true;
        return { jobId: 'j1', kind: 'audit.verification', status: 'succeeded', progress: 100 };
      },
    });
    const chip = await screen.findByTestId('verification-chip');
    await waitFor(() => {
      expect(chip.getAttribute('data-state')).toBe('valid');
    });
    expect(chip.textContent).toBe('Chain verified');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Verify now' }));
    await waitFor(() => {
      expect(screen.getByTestId('verification-job').getAttribute('data-status')).toBe('succeeded');
    });
    expect(
      h.server.requests.find((r) => r.method === 'POST' && r.url.pathname === '/api/v1/audit/verification'),
    ).toBeTruthy();
    await waitFor(() => {
      expect(screen.getByTestId('verification-chip').getAttribute('data-state')).toBe('broken');
    });
    expect(plain(screen.getByTestId('verification-chip').textContent)).toBe('1 chain broken');
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-120 audit CSV export', async () => {
    const saved: { blob: Blob; name: string }[] = [];
    let last: Blob | undefined;
    Object.assign(URL, {
      createObjectURL: vi.fn((blob: Blob) => {
        last = blob;
        return 'blob:test';
      }),
      revokeObjectURL: vi.fn(),
    });
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      if (last !== undefined) {
        saved.push({ blob: last, name: this.download });
      }
    });
    const h = await render();
    await within(await screen.findByTestId('audit-grid')).findByText('Rights changed');
    const user = userEvent.setup();
    await user.selectOptions(screen.getByRole('combobox', { name: 'Outcome' }), 'Failure');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await user.click(screen.getByRole('button', { name: 'Export CSV' }));
    await waitFor(() => {
      expect(saved).toHaveLength(1);
    });
    expect(saved[0]?.name).toBe('audit-20261218.csv');
    expect(await saved[0]?.blob.text()).toContain('rights.grantsChanged');
    const request = h.server.requests.find((r) => r.url.pathname === '/api/v1/audit/export');
    const query = auditRequests(h).at(-1)?.url.searchParams;
    expect(request?.url.searchParams.get('format')).toBe('csv');
    expect(request?.url.searchParams.get('outcome')).toBe('failure');
    expect(request?.url.searchParams.get('from')).toBe(query?.get('from'));
    expect(request?.url.searchParams.get('to')).toBe(query?.get('to'));
  });
});
