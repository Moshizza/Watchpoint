import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, type Handler } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ar from '../../i18n/locales/ar/app.json' with { type: 'json' };
import en from '../../i18n/locales/en/app.json' with { type: 'json' };
import fr from '../../i18n/locales/fr/app.json' with { type: 'json' };
import { draftOf, entry, renderConfig } from './test-support/fixtures.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');

afterEach(() => {
  vi.restoreAllMocks();
});

const status = {
  state: 'grace',
  issues: [{ kind: 'termExpired', since: '2026-12-10T00:00:00Z', graceUntil: '2027-01-09T00:00:00Z' }],
  evaluatedAt: '2026-12-25T00:00:00Z',
  licence: {
    licenceId: 'LIC-7',
    version: 2,
    edition: 'professional',
    modelKind: 'subscription',
    validUntil: '2026-12-10T00:00:00Z',
    nodeMatches: [{ nodeId: 'node-1', matchedCount: 4, chipKey: null }],
  },
  usage: {
    deviceUnits: 491,
    desktopSeats: 2,
    webSeats: 1,
    mobileUsers: 0,
    nodes: 1,
    remoteHosts: 0,
    features: ['int.milestone'],
    featuresKnown: true,
    unitsByClass: [
      { name: 'full', devices: 480, units: 480 },
      { name: 'light', devices: 110, units: 11 },
      { name: 'free', devices: 4, units: 0 },
    ],
    unitsByCategory: [
      { name: 'video', devices: 590, units: 491 },
      { name: 'unknown', devices: 4, units: 0 },
    ],
  },
  licensedFeatures: ['opt.scripting'],
  nodeNames: { 'node-1': 'Server room' },
  weakNodes: [] as { nodeId: string; name: string; missing: string[] }[],
  checkIn: null,
  releasedOn: '2026-12-01',
  quotas: { deviceUnits: 500, desktopSeats: 5, webSeats: null, mobileUsers: 0, nodes: 1, remoteHosts: 0 },
};

const prepared = {
  id: 'r1',
  kind: 'activation',
  document: '{"format":"watchpoint-licence-request/1","message":"Hello"}',
  sha256: 'abc123',
  status: 'prepared',
  createdAt: '2026-12-25T09:00:00Z',
  weakNodes: [],
};

const warnings = {
  settings: {
    recipients: [{ kind: 'contact', id: 'c1' }],
    email: true,
    sms: false,
    webhooks: [],
    daysBefore: [30, 14, 7, 1],
    dailyInGrace: true,
    tell: { term: true, checkIn: true, grace: true, restriction: true },
  },
  names: ['Office'],
  channels: [{ kind: 'email', instance: 'mail', room: true }],
  people: [
    {
      recipient: { kind: 'contact', id: 'c1' },
      name: 'Office',
      problem: null,
      channels: [
        {
          channel: 'email',
          problem: null,
          warning: { status: 'sent', at: '2026-12-25T08:00:00Z', nextAttemptAt: null, error: null },
          test: null,
        },
      ],
    },
  ],
};
type WarningsAnswer = Omit<typeof warnings, 'people'> & { people: unknown[] };

const warningsAnswer =
  (body: WarningsAnswer, version = 3): Handler =>
  () =>
    new Response(JSON.stringify(body), {
      headers: { 'Content-Type': 'application/json', ETag: `"${String(version)}"` },
    });

const licenceRoutes = (extra: Record<string, Handler> = {}, online = true): Record<string, Handler> => ({
  'GET /api/v1/licensing/status': () => status,
  'GET /api/v1/licensing/warnings': warningsAnswer(warnings),
  'GET /api/v1/notification-contacts': () => ({
    items: [
      { id: 'c1', name: 'Office' },
      { id: 'c2', name: 'Installer' },
    ],
  }),
  'GET /api/v1/licensing/requests': () => ({ items: [], online, chip: 'present' }),
  'GET /api/v1/licensing/forecast': () => ({ current: 491, added: 12.4, projected: 503.4, limit: 500 }),
  'POST /api/v1/auth/step-up': () => ({ stepUpToken: 'proof-1', expiresAt: '2026-12-25T20:00:00Z' }),
  ...extra,
});

const open = (extra: Record<string, Handler> = {}, online = true) =>
  renderConfig({
    permissions: ['config.licence', 'config.registry.edit'],
    initialEntries: ['/config/licence'],
    draft: draftOf({ entries: [entry('l1')] }),
    routes: licenceRoutes(extra, online),
  });

const verify = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.type(await screen.findByTestId('step-up-secret'), 'secret');
  await user.click(screen.getByRole('button', { name: 'Verify' }));
};

describe('licence panel', () => {
  it.each([
    ['running', 'they run until the next start of this server, and then stop'],
    ['stopped', 'they are stopped'],
    ['unknown', 'no server starts them any more'],
  ])('UIF-U-256 what is used and not included is said with what becomes of it: scripts %s', async (scripts, said) => {
    const issue = { kind: 'featureMissing', since: '2026-12-20T00:00:00Z', graceUntil: null };
    const withFeatures = (features: string[], more = {}) => ({
      ...status,
      issues: [{ ...issue, details: { features, ...more } }],
    });
    await open({
      'GET /api/v1/licensing/status': () => withFeatures(['int.milestone', 'opt.scripting'], { scripts }),
    });

    const line = await screen.findByTestId('licence-issue-featureMissing');
    expect(plain(line.textContent)).toContain('nothing is restricted');
    expect(plain(line.textContent)).toContain('What is set up goes on');
    expect(plain(line.textContent)).toContain(said);
  });

  it('UIF-U-257 what the server does not know yet is said and never shown as none', async () => {
    await open({
      'GET /api/v1/licensing/status': () => ({
        ...status,
        licence: { ...status.licence, modelKind: 'perpetual', validUntil: null },
        usage: { ...status.usage, remoteHosts: null, features: [], featuresKnown: false },
        licensedFeatures: [],
        releasedOn: null,
      }),
    });

    expect(plain((await screen.findByTestId('licence-usage-remoteHosts')).textContent)).toContain('not known of 0');
    expect(plain(screen.getByTestId('licence-features').textContent)).toContain('not all known yet');
    expect(plain(screen.getByTestId('licence-features').textContent)).not.toContain('No optional feature');
    expect(plain(screen.getByTestId('licence-status').textContent)).toContain('This version was released onnot known');
  });

  it('UIF-U-181 device units by class and by category', async () => {
    await open();

    const rows = async (id: string) =>
      within(await screen.findByTestId(id))
        .getAllByRole('row')
        .map((row) => [...row.children].map((cell) => plain(cell.textContent)));
    expect(await rows('licence-units-class')).toEqual([
      ['Class', 'Devices', 'Units'],
      ['Full (1 unit)', '480', '480'],
      ['Light (0.1 unit)', '110', '11'],
      ['Free', '4', '0'],
    ]);
    expect(await rows('licence-units-category')).toEqual([
      ['Category', 'Devices', 'Units'],
      ['Video', '590', '491'],
      ['Unknown type', '4', '0'],
    ]);
    expectNoUntranslatedText(screen.getByTestId('licence-usage'));
  });

  it('LIC-U-078 state, grace days, nodes match, use against quotas and the draft forecast', async () => {
    await open();

    const card = await screen.findByTestId('licence-status');
    expect(plain(card.textContent)).toContain('Grace period');
    expect(plain(card.textContent)).toContain('15 days left');
    expect(plain(card.textContent)).toContain('LIC-7, version 2');
    expect(plain(card.textContent)).toContain('Professional');
    expect(plain(screen.getByTestId('licence-nodes').textContent)).toContain('Server room4 of 5 hardware parts match');
    expect(plain(screen.getByTestId('licence-feature-opt.scripting').textContent)).toBe('Scriptinglicensed');
    expect(plain(screen.getByTestId('licence-feature-int.milestone').textContent)).toBe(
      'Integration: milestoneIn use without a licence',
    );
    expect(plain(screen.getByTestId('licence-usage-deviceUnits').textContent)).toContain('491 of 500');
    expect(plain(screen.getByTestId('licence-usage-webSeats').textContent)).toContain('1 of no limit');
    expect(plain((await screen.findByTestId('licence-forecast')).textContent)).toBe(
      'Publishing the current draft adds 12.4 units → 503.4 of 500.',
    );
    expectNoUntranslatedText(screen.getByTestId('licence-usage'));
    expectNoUntranslatedText(card);
  });

  it('LIC-U-078 a grace period that has ended says so, not "0 days left"', async () => {
    await open({
      'GET /api/v1/licensing/status': () => ({
        ...status,
        state: 'restricted',
        issues: [{ kind: 'termExpired', since: '2026-11-01T00:00:00Z', graceUntil: '2026-12-01T00:00:00Z' }],
      }),
    });

    const issue = await screen.findByTestId('licence-issue-termExpired');

    expect(issue.textContent).toContain('grace period over');
    expect(plain(issue.textContent)).not.toContain('0 days');
  });

  it.each([
    [{ first: 9.5, second: 10 }, true],
    [null, false],
  ])(
    'LIC-U-222 two counts that differ are shown with their numbers when these are known: %o',
    async (details, known) => {
      await open({
        'GET /api/v1/licensing/status': () => ({
          ...status,
          state: 'licensed',
          issues: [{ kind: 'countsDiffer', since: '2026-12-10T00:00:00Z', graceUntil: null, details }],
        }),
      });

      const line = plain((await screen.findByTestId('licence-issue-countsDiffer')).textContent);

      expect(line).toContain('do not agree');
      expect(line.includes('9.5 counted by this server, 10 in the database')).toBe(known);
    },
  );

  it.each([
    ['footprintMismatch', 'chip_key', 'chipKey'],
    ['nodeNotLicensed', 'chip_key', 'chipKey'],
    ['footprintMismatch', 'chip_unusable', 'chipUnusable'],
    ['footprintMismatch', undefined, 'footprintMismatch'],
  ] as const)(
    'LIC-U-235 %s (%s) says what happened and is one click away from a new request',
    async (kind, reason, text) => {
      const issue = { kind, since: '2026-12-25T00:00:00Z', graceUntil: '2027-01-08T00:00:00Z', details: { reason } };
      const licence = { ...status.licence, nodeMatches: [{ nodeId: 'node-1', matchedCount: 5, chipKey: false }] };
      open({ 'GET /api/v1/licensing/status': () => ({ ...status, state: 'grace', issues: [issue], licence }) });

      const line = await screen.findByTestId(`licence-issue-${kind}`);
      expect(line.textContent).toContain(en.config.licence.issues[text]);
      expect(screen.getByTestId('licence-nodes').textContent).toContain(en.config.licence.chip.differs);
      expect(screen.getByLabelText<HTMLSelectElement>('Request').value).toBe('activation');

      await userEvent.click(within(line).getByRole('button', { name: 'Ask for a new licence' }));

      expect(screen.getByLabelText<HTMLSelectElement>('Request').value).toBe('rehost');
      expect(document.activeElement).toBe(screen.getByLabelText('Request'));
    },
  );

  it.each(['present', 'missing', 'virtual', 'unusable', 'notSupported'] as const)(
    'LIC-U-235 the page says what the request can name (%s)',
    async (chip) => {
      open({ 'GET /api/v1/licensing/requests': () => ({ items: [], online: true, chip }) });

      expect((await screen.findByTestId('licence-chip')).textContent).toBe(en.config.licence.chip[chip]);
    },
  );

  it('LIC-U-079 the request shows everything that leaves, then is saved as a file or sent with a step-up', async () => {
    const user = userEvent.setup();
    const sent: unknown[] = [];
    const saved: string[] = [];
    Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:test'), revokeObjectURL: vi.fn() });
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      saved.push(this.download);
    });
    await open({
      'POST /api/v1/licensing/requests': ({ body }) => {
        sent.push(body);
        return prepared;
      },
      'POST /api/v1/licensing/requests/{id}/file': () =>
        new Response('{}', { headers: { 'Content-Disposition': 'attachment; filename="watchpoint-r1.wprq"' } }),
      'POST /api/v1/licensing/requests/{id}/submit': ({ body }) => {
        sent.push(body);
        return new Response(null, { status: 204 });
      },
    });

    await user.type(await screen.findByLabelText('Activation code'), 'ORDER-1');
    await user.click(screen.getByRole('button', { name: 'Preview' }));
    const preview = await screen.findByTestId('request-preview');
    expect(preview.textContent).toContain('"message": "Hello"');
    expect(plain(preview.textContent)).toContain('abc123');
    expect(sent).toEqual([{ kind: 'activation', activationCode: 'ORDER-1', message: '', country: '' }]);
    await user.click(within(preview).getByRole('button', { name: 'Save request file' }));
    await waitFor(() => expect(saved).toEqual(['watchpoint-r1.wprq']));
    await user.click(within(preview).getByRole('button', { name: 'Send online' }));
    await verify(user);

    await waitFor(() => expect(sent[1]).toEqual({ sha256: 'abc123', stepUpToken: 'proof-1' }));
  });

  it('LIC-U-079 without a portal there is nothing to send; a waiting request can be given up', async () => {
    const user = userEvent.setup();
    const closed: string[] = [];
    await open(
      {
        'GET /api/v1/licensing/requests': () => ({
          items: [{ ...prepared, id: 'r9', status: 'submitted', message: '<b>Please wait</b>' }],
          online: false,
          chip: 'missing',
        }),
        'POST /api/v1/licensing/requests': () => prepared,
        'POST /api/v1/licensing/requests/{id}/close': ({ params }) => {
          closed.push(params['id'] ?? '');
          return new Response(null, { status: 204 });
        },
      },
      false,
    );

    const row = await screen.findByTestId('request-r9');
    // What the portal wrote is text, never markup.
    expect(row.textContent).toContain('<b>Please wait</b>');
    await user.click(within(row).getByRole('button', { name: 'Stop waiting' }));
    const ask = await screen.findByTestId('confirm-dialog');
    expect(ask.textContent).toContain('import its file here');
    expect(closed).toEqual([]);
    await user.click(within(ask).getByRole('button', { name: 'Stop waiting' }));
    await waitFor(() => expect(closed).toEqual(['r9']));
    await user.click(screen.getByRole('button', { name: 'Preview' }));
    const preview = await screen.findByTestId('request-preview');
    expect(within(preview).queryByRole('button', { name: 'Send online' })).toBeNull();
  });

  it('LIC-U-079 a licence file is imported after a step-up, and a refusal is shown', async () => {
    const user = userEvent.setup();
    const bodies: unknown[] = [];
    await open({
      'POST /api/v1/licensing/licence': ({ body }) => {
        bodies.push(body);
        return json({}, 200);
      },
    });
    const input = await screen.findByTestId('licence-file');

    fireEvent.change(input, { target: { files: [new File(['{"signed":1}'], 'site.wplic')] } });
    expect(bodies).toEqual([]);
    await verify(user);

    await waitFor(() => expect(bodies).toEqual([{ licence: '{"signed":1}', stepUpToken: 'proof-1' }]));
    expect(await screen.findByText('The licence was imported.')).toBeTruthy();
    fireEvent.change(input, { target: { files: [new File(['x'.repeat(300_000)], 'big.wplic')] } });
    expect(await screen.findByText('The licence file is too large.')).toBeTruthy();
    expect(screen.queryByTestId('step-up-secret')).toBeNull();
  });

  it('LIC-U-284 a server with fewer than five hardware parts is a quiet line on the page and in the request', async () => {
    const weakNodes = [
      { nodeId: 'node-1', name: 'Server room', missing: ['board'] },
      { nodeId: 'node-2', name: 'Annex', missing: ['board', 'disk'] },
    ];
    open({
      'GET /api/v1/licensing/status': () => ({ ...status, issues: [], weakNodes }),
      'POST /api/v1/licensing/requests': () => ({ ...prepared, weakNodes: weakNodes.slice(0, 1) }),
    });

    const part = await within(await screen.findByTestId('licence-status')).findByTestId('licence-weak-nodes');
    expect(part.closest('[role=alert]')).toBeNull();
    const lines = within(part).getAllByRole('listitem');
    const text = (line: HTMLElement | undefined) => plain(line?.textContent);
    expect(text(lines[0])).toBe('Server room: 4 of 5 hardware parts can be named for the licence. Missing: mainboard.');
    expect(text(lines[1])).toContain('Annex: 3 of 5');
    expect(text(lines[1])).toContain('Missing: mainboard and disk.');
    expect(text(lines[1])).toContain(en.config.licence.weak.few);
    expect(part.textContent).toContain(en.config.licence.weak.board);
    expect(part.textContent).toContain(en.config.licence.weak.help);
    expectNoUntranslatedText(part);

    await userEvent.click(screen.getByRole('button', { name: en.config.licence.request.preview }));
    const preview = within(await screen.findByTestId('request-preview')).getByTestId('licence-weak-nodes');
    expect(within(preview).getAllByRole('listitem')).toHaveLength(1);
  });

  it('LIC-U-285 parts that could not be read are not called other hardware', async () => {
    const issue = {
      kind: 'footprintMismatch',
      since: '2026-12-20T00:00:00Z',
      graceUntil: '2027-01-03T00:00:00Z',
      details: { matched: 2, reason: 'parts_unreadable' },
    };
    open({ 'GET /api/v1/licensing/status': () => ({ ...status, issues: [issue] }) });

    const line = (await screen.findByTestId('licence-issue-footprintMismatch')).textContent;
    expect(line).toContain(en.config.licence.issues.partsUnreadable);
    expect(line).not.toContain(en.config.licence.issues.footprintMismatch);
  });

  it('LIC-U-289 the page says when the licence checked in, and why the last check-in failed', async () => {
    const texts = en.config.licence.checkIn;
    let checkIn: unknown = { portalMissing: false, lastSuccessAt: '2026-12-24T09:30:00Z', failure: null };
    const show = async () => {
      const { unmount } = await open({ 'GET /api/v1/licensing/status': () => ({ ...status, issues: [], checkIn }) });
      const part = await screen.findByTestId('licence-check-in');
      const text = plain(part.textContent);
      expectNoUntranslatedText(part);
      unmount();
      return text;
    };

    const fine = await show();
    expect(fine).toMatch(/^Last check-in with the portal: .*24/);
    expect(fine).not.toContain('failed');

    for (const [failure, reason] of Object.entries(texts.reasons)) {
      checkIn = { portalMissing: false, lastSuccessAt: '2026-12-24T09:30:00Z', failure };
      expect(await show()).toContain(`The last check-in failed. ${reason}`);
    }

    // Without a portal nothing else counts.
    checkIn = { portalMissing: true, lastSuccessAt: null, failure: 'unreachable' };
    const missing = await show();
    expect(missing).toContain(texts.none);
    expect(missing).toContain(texts.portalMissing);
    expect(missing).not.toContain(texts.reasons.unreachable);
  });

  it('LIC-U-289 the import says at once that the licence needs a portal and none is set', async () => {
    const user = userEvent.setup();
    await open({ 'POST /api/v1/licensing/licence': () => json({ portalMissing: true }, 200) });
    fireEvent.change(await screen.findByTestId('licence-file'), {
      target: { files: [new File(['{"signed":1}'], 'site.wplic')] },
    });
    await verify(user);

    expect(await screen.findByText('The licence was imported.')).toBeTruthy();
    expect(screen.getByText(en.config.licence.checkIn.portalMissing)).toBeTruthy();
  });

  it('LIC-U-080 every licence text exists in English, French and Arabic', () => {
    const keys = (node: unknown, path: string): string[] =>
      typeof node === 'object' && node !== null
        ? Object.entries(node).flatMap(([key, value]) => keys(value, `${path}.${key}`))
        : [path];
    const texts = (bundle: typeof en) => keys({ page: bundle.config.licence, banner: bundle.shell.licence }, '');

    expect(texts(fr)).toEqual(texts(en));
    expect(texts(ar)).toEqual(texts(en));
    expect(texts(en).length).toBeGreaterThan(50);
  });

  it('LIC-U-142 the licence banner of the system topic shows and leaves; a licensed site shows none', async () => {
    const h = await open();
    await waitFor(() => expect(h.live.subscriptions.get('system')).toBeDefined());
    const state = (code: string | null) => [['n1', 'node-1', '1.0.0', false, code]];

    act(() => h.live.emitSnapshot('system', state('restricted'), 1));

    const banner = await screen.findByTestId('licence-banner');
    expect(banner.textContent).toContain('supervision continues');
    // More serious than a trial by more than its colour.
    expect([banner.getAttribute('role'), banner.querySelector('svg')?.getAttribute('class')]).toEqual([
      'alert',
      expect.stringContaining('lucide-shield-alert'),
    ]);
    // A trial takes no line of its own: the alarms keep their room.
    act(() => h.live.emitDelta('system', state('trial')[0] as never, 2));
    await waitFor(() => expect(screen.getByTestId('licence-banner').getAttribute('role')).toBe('status'));
    expect(screen.getAllByTestId('licence-banner')).toHaveLength(1);
    expect(screen.getByTestId('licence-banner').closest('header')).not.toBeNull();
    // Every other state has a line of its own, with its whole text at hand.
    for (const code of ['trialEnding', 'termEnding', 'grace', 'unlicensed']) {
      act(() => h.live.emitDelta('system', state(code)[0] as never, 3));
      await waitFor(() => expect(screen.getByTestId('licence-banner').closest('header')).toBeNull());
      const line = screen.getByTestId('licence-banner');
      expect(within(line).getByRole('button').getAttribute('title')).toBe(line.textContent);
    }
    act(() => h.live.emitDelta('system', state(null)[0] as never, 4));
    await waitFor(() => expect(screen.queryByTestId('licence-banner')).toBeNull());
  });

  it('UIF-U-249 the end of a licence is on both sides with its date, as a quiet line that leaves the alarms their room', async () => {
    const h = await open();
    await waitFor(() => expect(h.live.subscriptions.get('system')).toBeDefined());
    const state = (code: string) => [
      ['n1', 'node-1', '1.0.0', false, code, null, [new Date('2027-06-01T10:00:00Z'), 0]],
    ];

    act(() => h.live.emitSnapshot('system', state('termEnding'), 1));

    const banner = await screen.findByTestId('licence-banner');
    expect(banner.textContent).toMatch(/The licence ends on .*27/);
    expect(banner.getAttribute('role')).toBe('status');
    act(() => h.live.emitDelta('system', state('trialEnding')[0] as never, 2));
    await waitFor(() => expect(screen.getByTestId('licence-banner').textContent).toMatch(/The trial ends on .*27/));
  });

  it('UIF-U-250 the licence page says how many days are left before the end', async () => {
    await open({
      'GET /api/v1/licensing/status': () => ({
        ...status,
        state: 'licensed',
        issues: [{ kind: 'termEnding', since: '2027-05-10T10:00:00Z', graceUntil: null }],
        evaluatedAt: '2027-05-20T10:00:00Z',
        licence: { ...status.licence, validUntil: '2027-06-01T10:00:00Z' },
      }),
    });

    const line = await screen.findByTestId('licence-issue-termEnding');
    expect(line.textContent).toContain('The licence ends soon');
    expect(line.textContent).toContain('12');
  });

  it('UIO-U-147 a drained node of which nobody took the work over says so on every screen until that ends', async () => {
    const h = await open();
    await waitFor(() => expect(h.live.subscriptions.get('system')).toBeDefined());
    const state = (cluster: string | null) => [['n1', 'node-1', '1.0.0', false, null, cluster]];

    act(() => h.live.emitSnapshot('system', state('drainedAlone'), 1));
    const banner = await screen.findByTestId('cluster-banner');
    expect([banner.getAttribute('role'), banner.textContent]).toEqual(['alert', en.shell.cluster.drainedAlone]);
    expect([fr.shell.cluster.drainedAlone, ar.shell.cluster.drainedAlone].every((text) => text.length > 20)).toBe(true);
    expect(screen.queryByTestId('licence-banner')).toBeNull();

    act(() => h.live.emitDelta('system', state(null)[0] as never, 2));
    await waitFor(() => expect(screen.queryByTestId('cluster-banner')).toBeNull());

    // An event log that records nothing (HST §7.5) has the same line.
    for (const [index, code] of (['eventLogFull', 'eventLogNotWriting'] as const).entries()) {
      act(() => h.live.emitDelta('system', state(code)[0] as never, 3 + index));
      await waitFor(() => expect(screen.getByTestId('cluster-banner').textContent).toBe(en.shell.cluster[code]));
      expect([fr.shell.cluster[code], ar.shell.cluster[code]].every((text) => text.length > 20)).toBe(true);
    }
  });

  it('UIF-U-251 people, channels and days are chosen and saved against the version that was read', async () => {
    const user = userEvent.setup();
    const sent: unknown[] = [];
    await open({
      'PUT /api/v1/licensing/warnings': (call) => {
        sent.push([call.request.headers.get('If-Match'), call.body]);
        return warningsAnswer({ ...warnings, settings: call.body as typeof warnings.settings }, 4)(call);
      },
    });
    const part = await screen.findByTestId('licence-warnings');
    const save = within(part).getByRole('button', { name: 'Save' });
    expect(save).toHaveProperty('disabled', true);

    await user.type(within(part).getByRole('searchbox', { name: 'Who is warned' }), 'inst');
    await user.click(await within(part).findByRole('button', { name: /Installer/ }));
    await user.click(within(part).getByRole('checkbox', { name: 'SMS' }));
    await user.click(within(part).getByRole('checkbox', { name: 'The site is restricted' }));
    const days = within(part).getByRole('textbox', { name: 'Days before the end' });
    await user.clear(days);
    expect(save).toHaveProperty('disabled', true);
    await user.type(days, '10, 91');
    expect(days.getAttribute('aria-invalid')).toBe('true');
    await user.clear(days);
    await user.type(days, '3 ،20');
    await user.click(save);

    await waitFor(() => {
      expect(sent).toEqual([
        [
          '"3"',
          {
            ...warnings.settings,
            recipients: [...warnings.settings.recipients, { kind: 'contact', id: 'c2' }],
            sms: true,
            daysBefore: [20, 3],
            tell: { ...warnings.settings.tell, restriction: false },
          },
        ],
      ]);
    });
    await waitFor(() => {
      expect(within(part).getByRole('button', { name: 'Send a test' })).toHaveProperty('disabled', false);
    });
  });

  it('UIF-U-252 a test is sent, and each message says where it is and why', async () => {
    const user = userEvent.setup();
    const reach = (part: object) => ({ channel: 'email', problem: null, warning: null, test: null, ...part });
    const state = (part: object) => ({
      status: 'waiting',
      at: '2026-12-25T08:00:00Z',
      nextAttemptAt: null,
      error: null,
      ...part,
    });
    const person = (name: string, channels: object[], problem: string | null = null) => ({
      recipient: { kind: 'user', id: name },
      name,
      problem,
      channels,
    });
    let tests = 0;
    await open({
      'GET /api/v1/licensing/warnings': warningsAnswer({
        ...warnings,
        channels: [
          { kind: 'email', instance: 'mail', room: true },
          { kind: 'webhook', instance: 'erp', room: false },
        ],
        people: [
          person('Ada', [
            reach({ warning: state({ error: 'licence_room', nextAttemptAt: '2026-12-25T09:00:00Z' }) }),
            reach({ channel: 'sms', problem: 'noChannel' }),
            reach({ channel: 'webhook', problem: 'noRoom' }),
          ]),
          person('Bob', [
            reach({ problem: 'notVerified', test: state({ status: 'failed', error: '550 no mailbox' }) }),
          ]),
          person('Cleo', [
            reach({ warning: state({ status: 'notSent', error: 'notifications.message.no_longer_due' }) }),
          ]),
          person('', [], 'unknown'),
        ],
      }),
      'POST /api/v1/licensing/warnings/test': () => {
        tests += 1;
        return new Response(null, { status: 204 });
      },
    });

    await user.click(await screen.findByRole('button', { name: 'Send a test' }));
    await waitFor(() => {
      expect(tests).toBe(1);
    });
    expect(screen.getByText(/quota is too small/)).toBeDefined();
    const table = screen.getByTestId('warned-people');
    const rows = within(table)
      .getAllByRole('row')
      .slice(1)
      .map((row) => plain(row.textContent));
    expect(rows).toHaveLength(6);
    expect(rows[0]).toMatch(/Ada.*E-mail.*Waiting.*kept for alarms.*Next attempt: .*None yet/);
    expect(rows[1]).toMatch(/SMS.*not set up/);
    expect(rows[2]).toMatch(/quota.*no room/);
    expect(rows[3]).toMatch(/Bob.*not verified.*Not delivered.*550 no mailbox/);
    expect(rows[4]).toMatch(/Cleo.*Not sent.*renewed/);
    expect(rows[5]).toMatch(/does not exist any more/);
    expectNoUntranslatedText(screen.getByTestId('licence-warnings'));
  });

  it.each([true, false])(
    'UIF-U-253 a missing mail server is said, with the way to its page for who may see it: %s',
    async (may) => {
      await renderConfig({
        permissions: ['config.licence', ...(may ? ['config.notifications.view'] : [])],
        initialEntries: ['/config/licence'],
        culture: 'ar',
        routes: licenceRoutes({ 'GET /api/v1/licensing/warnings': warningsAnswer({ ...warnings, channels: [] }) }),
      });

      const part = await screen.findByTestId('licence-warnings');

      const texts = ar.config.licence.warnings;
      expect(within(part).getAllByText(texts.notReady)).toHaveLength(2);
      expect(within(part).queryAllByRole('link', { name: texts.channelsPage })).toHaveLength(may ? 1 : 0);
      expect(within(part).queryAllByText(texts.channelsElsewhere)).toHaveLength(may ? 0 : 1);
      expectNoUntranslatedText(part);
    },
  );

  it('UIF-U-254 after a choice the focus stays in the field, by keyboard and by mouse', async () => {
    const user = userEvent.setup();
    await open();
    const field = await screen.findByTestId('warning-recipients');
    const search = within(field).getByRole('searchbox', { name: 'Who is warned' });
    await user.type(search, 'inst');
    (await within(field).findByRole('button', { name: /^Installer/ })).focus();
    await user.keyboard('{Enter}');
    await within(field).findByRole('button', { name: /^Remove.*Installer/ });
    expect(document.activeElement).toBe(search);

    // Somebody is taken away: on to the next one, and after the last one to the search.
    await user.click(within(field).getByRole('button', { name: /^Remove.*Office/ }));
    expect(document.activeElement).toBe(within(field).getByRole('button', { name: /^Remove.*Installer/ }));
    await user.keyboard('{Enter}');
    expect(document.activeElement).toBe(search);

    await user.click(search);
    await user.click(await within(field).findByRole('button', { name: /^Installer/ }));
    expect(document.activeElement).toBe(search);
  });

  it('UIF-U-259 after a choice the list is closed, and opens again by key, by typing and by a click', async () => {
    const user = userEvent.setup();
    await open();
    const field = await screen.findByTestId('warning-recipients');
    const search = within(field).getByRole('searchbox', { name: 'Who is warned' });
    const entry = (name: string) => within(field).queryByRole('button', { name: new RegExp(`^${name}`) });
    const closed = () => {
      expect([entry('Office'), entry('Installer')]).toEqual([null, null]);
      expect(document.activeElement).toBe(search);
    };

    // The last one that is taken away leaves it closed too.
    await user.click(within(field).getByRole('button', { name: /^Remove.*Office/ }));
    closed();
    await user.click(search);
    await user.click(await within(field).findByRole('button', { name: /^Office/ }));
    closed();
    await user.keyboard('{ArrowDown}');
    expect(entry('Installer')).not.toBeNull();

    await user.click(entry('Installer') as HTMLElement);
    closed();
    await user.click(within(field).getByRole('button', { name: /^Remove.*Office/ }));
    await user.click(search);
    await user.click(await within(field).findByRole('button', { name: /^Office/ }));
    closed();
    await user.click(within(field).getByRole('button', { name: /^Remove.*Installer/ }));
    await user.click(within(field).getByRole('button', { name: /^Remove.*Office/ }));
    closed();
    await user.keyboard('i');
    expect(await within(field).findByRole('button', { name: /^Installer/ })).toBeTruthy();
  });

  it.each([
    ['en' as const, en],
    ['fr' as const, fr],
    ['ar' as const, ar],
  ])(
    'UIF-U-255 why a message did not go out is said in the language, beside the original words: %s',
    async (culture, bundle) => {
      const texts = bundle.config.licence.warnings.errors;
      const errors: [string, string][] = [
        ['SocketException: Connection refused', texts.connection],
        ['no connection: ConnectionError', texts.connection],
        ['no connection: ConnectionError: Connection refused (hooks.example.com:443)', texts.connection],
        [
          'no connection: SecureConnectionError: The SSL connection could not be established, see inner exception.',
          texts.secure,
        ],
        ['timeout', texts.timeout],
        ['SslHandshakeException: bad certificate', texts.secure],
        ['AuthenticationException: 535', texts.signIn],
        ['http 401', texts.signIn],
        ['smtp 550: no mailbox', texts.refused],
        ['twilio 21211', texts.refused],
        ['modem noNetwork', texts.modem],
        ['message.too_large', texts.tooLarge],
        ['signing secret unavailable: secrets.not_found', texts.settings],
        ['a word nobody knows yet', texts.other],
      ];
      await renderConfig({
        permissions: ['config.licence'],
        initialEntries: ['/config/licence'],
        culture,
        routes: licenceRoutes({
          'GET /api/v1/licensing/warnings': warningsAnswer({
            ...warnings,
            people: errors.map(([error], index) => ({
              recipient: { kind: 'user', id: String(index) },
              name: `Person ${String(index)}`,
              problem: null,
              channels: [
                {
                  channel: 'email',
                  problem: null,
                  warning: { status: 'failed', at: '2026-12-25T08:00:00Z', nextAttemptAt: null, error },
                  test: null,
                },
              ],
            })),
          }),
        }),
      });

      const rows = within(await screen.findByTestId('warned-people'))
        .getAllByRole('row')
        .slice(1);
      errors.forEach(([error, text], index) => {
        const row = within(rows[index] as HTMLElement);
        expect(row.getByText(text)).toBeDefined();
        expect(row.getByText(error).getAttribute('dir')).toBe('ltr');
      });
      expectNoUntranslatedText(screen.getByTestId('licence-warnings'));
    },
  );
});
