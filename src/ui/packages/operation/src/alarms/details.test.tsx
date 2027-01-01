import axe from 'axe-core';
import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { device, liveState, loc } from '../test-support/fixtures.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { shelveChoices } from './dialogs.tsx';
import { alarmsExtension } from './extension.tsx';
import { messagesInterval } from './history.ts';
import type { TimelineEntry } from './hooks.ts';
import type { AlarmItem } from './model.ts';
import type { Procedure } from './procedure.ts';
import { alarm } from './test-utils.ts';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[⁨⁩]/g, '');
const noContent = () => new Response(null, { status: 204 });

interface Setup {
  item?: AlarmItem;
  procedure?: Procedure;
  timeline?: TimelineEntry[];
  routes?: Record<string, Handler>;
  typesBundle?: object;
}

async function openDetails(setup: Setup = {}) {
  const item = setup.item ?? alarm({ id: 'al-1' });
  const h = await renderOperation({
    signedIn: true,
    extensions: [alarmsExtension],
    initialEntries: ['/explore'],
    ...(setup.typesBundle === undefined ? {} : { typesBundle: setup.typesBundle }),
    routes: {
      'GET /api/v1/locations': () => ({
        items: [loc('loc-a', null, 'Campus'), loc('loc-b', 'loc-a', 'Building B')],
        nextCursor: null,
      }),
      'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
      'GET /api/v1/devices/{id}': ({ params }) => device(params['id'] ?? '', 'Front door'),
      'GET /api/v1/site': () => ({ id: 's', defaultTimezone: 'UTC', version: 1 }),
      'GET /api/v1/alarms/{id}': () => ({
        alarm: item,
        timeline: setup.timeline ?? [],
        ...(setup.procedure === undefined ? {} : { procedure: setup.procedure, procedureAnswers: {} }),
      }),
      'POST /api/v1/alarms/{id}/procedure/{stepId}': noContent,
      'POST /api/v1/alarms/{id}/take': noContent,
      'POST /api/v1/alarms/{id}/transfer': noContent,
      'POST /api/v1/alarms/{id}/shelve': noContent,
      'POST /api/v1/alarms/{id}/close': noContent,
      'POST /api/v1/alarms/{id}/comment': noContent,
      ...setup.routes,
    },
  });
  await screen.findByTestId('alarm-console');
  await waitFor(() => expect(h.live.subscriptions.get('alarms')).toBeDefined());
  act(() => h.live.emitSnapshot('alarms', [item], 1));
  fireEvent.click(await screen.findByTestId('alarm-open'));
  const details = await screen.findByTestId('alarm-details');
  await waitFor(() => expect(h.server.requests.some((r) => r.url.pathname === `/api/v1/alarms/${item.id}`)).toBe(true));
  return { h, item, details };
}

/** A timeline entry as the server writes it: the alarm's state, priority and count after the transition. */
const entry = (n: number, kind: string, state: string, detail: object | null = null): TimelineEntry => ({
  time: `2026-12-09T10:00:0${n}Z`,
  recordId: `r${n}`,
  kind,
  actorUser: null,
  body: { state, priority: 150, count: 1, detail },
});

/** A server whose history is behind: `GET /alarms/al-1` answers with what `history.entries` holds at that moment. */
function lateHistory() {
  const history = { entries: [entry(0, 'alarm.raised', 'active')], reads: 0 };
  const item = alarm({ id: 'al-1' });
  const route: Handler = () => {
    history.reads += 1;
    return { alarm: item, timeline: [...history.entries] };
  };
  return { history, item, routes: { 'GET /api/v1/alarms/{id}': route } };
}

const sleep = (milliseconds: number) => new Promise((resolve) => setTimeout(resolve, milliseconds));

const posts = (h: Awaited<ReturnType<typeof openDetails>>['h'], prefix = '/api/v1/alarms') =>
  h.server.requests.filter((r) => r.method === 'POST' && r.url.pathname.startsWith(prefix));

/** Uploads answered at once: `status` 201 with this file id, else a problem. */
function stubUploads(id: string) {
  const uploads = { status: 201, urls: [] as string[] };
  class Xhr {
    status = 0;
    responseText = '';
    upload = {};
    onload?: () => void;
    open = (_method: string, url: string) => void uploads.urls.push(url);
    setRequestHeader = () => undefined;
    send = () => {
      this.status = uploads.status;
      this.responseText = JSON.stringify(
        uploads.status === 201 ? { id } : { status: uploads.status, code: 'files.disk.full' },
      );
      this.onload?.();
    };
  }
  vi.stubGlobal('XMLHttpRequest', Xhr);
  return uploads;
}

const procedure = (steps: Procedure['steps']): Procedure => ({ id: 'p1', name: 'Door procedure', steps, version: 3 });

describe('alarm details', () => {
  it('UIO-U-045 details summary with live source state', async () => {
    const { h } = await openDetails({ item: alarm({ id: 'al-1', priority: 42, band: 'critical', count: 3 }) });
    expect(screen.getByTestId('details-band').textContent).toBe('Critical');
    await waitFor(() => expect(screen.getByTestId('details-location').textContent).toBe('Campus › Building B'));
    expect(within(screen.getByTestId('details-source')).getByText('Front door')).toBeTruthy();
    expect(screen.getByTestId('details-count').textContent).toBe('3');
    expect(screen.getByTestId('details-last')).toBeTruthy();
    await waitFor(() => expect(h.live.subscriptions.has('devices')).toBe(true));
    act(() => h.live.emitSnapshot('devices', [liveState('d1', 'alarm')], 1));
    await waitFor(() => expect(within(screen.getByTestId('details-source')).getByText('Alarm')).toBeTruthy());
  });

  it('UIO-U-100 details are marked stale while the live connection is lost', async () => {
    const { h } = await openDetails();
    const details = screen.getByTestId('alarm-details');
    expect(within(details).queryByTestId('stale-note')).toBeNull();
    act(() => h.liveStatus.set('reconnecting'));
    expect(within(details).getByTestId('stale-note')).toBeTruthy();
  });

  it('UIO-U-103 details are read once, not again after every render', async () => {
    const { h } = await openDetails({ timeline: [entry(0, 'alarm.raised', 'active')] });
    const reads = () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/alarms/al-1').length;
    await screen.findByTestId('details-location');
    const before = reads();
    act(() => h.liveStatus.set('reconnecting'));
    act(() => h.liveStatus.set('connected'));
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(reads()).toBe(before);
  });

  it('UIO-U-046 procedure: instruction and checklist steps saved', async () => {
    const { h } = await openDetails({
      procedure: procedure([
        { id: 'look', kind: 'instruction', label: 'Look at the camera', mandatory: true },
        { id: 'check', kind: 'checklist', label: 'Check', mandatory: false, parameters: { items: ['Door', 'Lock'] } },
      ]),
    });
    expect(plain(screen.getByTestId('procedure-progress').textContent)).toBe('0 of 2 steps');
    const steps = await screen.findAllByTestId('procedure-step');
    fireEvent.click(within(steps[0] as HTMLElement).getByTestId('step-done'));
    await waitFor(() =>
      expect(posts(h).map((r) => [r.url.pathname, r.body])).toEqual([
        ['/api/v1/alarms/al-1/procedure/look', { value: 'done' }],
      ]),
    );
    const confirm = within(steps[1] as HTMLElement).getByTestId('step-confirm') as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.click(screen.getByTestId('step-check-0'));
    fireEvent.click(screen.getByTestId('step-check-1'));
    fireEvent.click(confirm);
    await waitFor(() => expect(posts(h)[1]?.body).toEqual({ value: '0,1' }));
    expect(plain(screen.getByTestId('procedure-progress').textContent)).toBe('2 of 2 steps');
  });

  it('UIO-U-047 procedure: question branching', async () => {
    const { h } = await openDetails({
      procedure: procedure([
        {
          id: 'intruder',
          kind: 'question',
          label: 'Intruder visible?',
          mandatory: true,
          parameters: {
            choices: [
              { value: 'yes', label: 'Yes' },
              { value: 'no', label: 'No' },
            ],
          },
          branches: [{ answer: 'no', gotoStepId: 'report' }],
        },
        { id: 'police', kind: 'instruction', label: 'Call the police', mandatory: true },
        { id: 'report', kind: 'instruction', label: 'Write a report', mandatory: false },
      ]),
    });
    const ids = () => screen.getAllByTestId('procedure-step').map((s) => s.dataset['step']);
    expect(ids()).toEqual(['intruder', 'police', 'report']);
    fireEvent.click(screen.getByTestId('step-choice-no'));
    expect(ids()).toEqual(['intruder', 'report']);
    await waitFor(() => expect(posts(h)[0]?.body).toEqual({ value: 'no' }));
    fireEvent.click(screen.getByTestId('step-choice-yes'));
    expect(ids()).toEqual(['intruder', 'police', 'report']);
  });

  it('UIO-U-048 procedure: input types', async () => {
    const { h } = await openDetails({
      procedure: procedure([
        { id: 'badge', kind: 'input', label: 'Badge number', mandatory: false, parameters: { type: 'number' } },
        {
          id: 'cause',
          kind: 'input',
          label: 'Cause',
          mandatory: false,
          parameters: { type: 'choice', choices: [{ value: 'wind', label: 'Wind' }] },
        },
      ]),
    });
    const input = screen.getByTestId('step-input') as HTMLInputElement;
    expect(input.type).toBe('number');
    fireEvent.change(input, { target: { value: '4711' } });
    fireEvent.click(screen.getByTestId('step-save'));
    fireEvent.click(screen.getByTestId('step-choice-wind'));
    await waitFor(() =>
      expect(posts(h).map((r) => [r.url.pathname.split('/').at(-1), r.body])).toEqual([
        ['badge', { value: '4711' }],
        ['cause', { value: 'wind' }],
      ]),
    );
  });

  it('UIO-U-146 the photo of a step is sent for the alarm and the answer names it', async () => {
    const id = '01a2b0e6-7220-7f2d-a4bc-2b9a98a417c6';
    const uploads = stubUploads(id);
    try {
      const { h, details } = await openDetails({
        procedure: procedure([
          { id: 'photo', kind: 'input', label: 'Photo of the door', mandatory: true, parameters: { type: 'photo' } },
        ]),
        timeline: [entry(0, 'alarm.procedureAnswered', 'active', { step: 'photo', answer: id, attachments: [id] })],
        routes: { 'GET /api/v1/files/{id}': () => ({ id, name: 'door.jpg', contentType: 'image/jpeg' }) },
      });
      const pick = (file: File) => fireEvent.change(screen.getByTestId('step-photo'), { target: { files: [file] } });

      // What is no photo is refused here.
      pick(new File(['x'], 'plan.pdf', { type: 'application/pdf' }));
      expect(screen.getByTestId('step-photo-refused')).toBeTruthy();
      expect(uploads.urls).toEqual([]);

      // Without the file there is no answer, and it can be chosen again.
      uploads.status = 503;
      pick(new File(['x'], 'door.jpg', { type: 'image/jpeg' }));
      await waitFor(() => expect(uploads.urls).toHaveLength(1));
      await waitFor(() => expect((screen.getByTestId('step-photo') as HTMLInputElement).disabled).toBe(false));
      expect(posts(h)).toEqual([]);

      uploads.status = 201;
      pick(new File(['x'], 'door.jpg', { type: 'image/jpeg' }));
      await waitFor(() =>
        expect(posts(h).map((r) => [r.url.pathname, r.body])).toEqual([
          ['/api/v1/alarms/al-1/procedure/photo', { value: id }],
        ]),
      );
      expect(uploads.urls.at(-1)).toContain('entityId=al-1');
      const steps = within(details).getByTestId('procedure');
      expect((await within(steps).findByTestId('timeline-file-name')).textContent).toBe('door.jpg');

      // The timeline names the step and has the photo, not its id.
      const line = within(details).getByTestId('timeline-entry');
      expect(within(line).getByTestId('timeline-detail').textContent).toBe('Photo of the door');
      expect((await within(line).findByTestId('timeline-file-name')).textContent).toBe('door.jpg');
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('UIO-U-049 procedure: action button executes command with rights', async () => {
    const steps = procedure([
      {
        id: 'lock',
        kind: 'action',
        label: 'Lock the door',
        mandatory: true,
        parameters: { command: { path: 'lockable.lock', arguments: { mode: 'hard' } } },
      },
    ]);
    const { h } = await openDetails({
      procedure: steps,
      routes: {
        'GET /api/v1/devices/{id}/commands': () => [
          {
            command: 'lockable.lock',
            risk: 'normal',
            batchable: true,
            requiresReason: false,
            stepUp: false,
            parameters: null,
          },
        ],
        'POST /api/v1/commands': () => ({ id: 'cmd-9', state: 'requested' }),
      },
    });
    const run = (await screen.findByTestId('step-run')) as HTMLButtonElement;
    await waitFor(() => expect(run.disabled).toBe(false));
    fireEvent.click(run);
    await waitFor(() => {
      const sent = posts(h, '/api/v1/commands')[0]?.body as Record<string, unknown> | undefined;
      expect(sent?.['target']).toEqual({ deviceId: 'd1' });
      expect(sent?.['command']).toBe('lockable.lock');
      expect(sent?.['arguments']).toEqual({ mode: 'hard' });
    });
    await waitFor(() => expect(posts(h)[0]?.body).toEqual({ value: 'cmd-9' }));
  });

  it('UIO-U-049 action refused without the right to run the command', async () => {
    await openDetails({
      procedure: procedure([
        {
          id: 'lock',
          kind: 'action',
          label: 'Lock',
          mandatory: false,
          parameters: { command: { path: 'lockable.lock' } },
        },
      ]),
      routes: { 'GET /api/v1/devices/{id}/commands': () => [] },
    });
    expect(await screen.findByTestId('step-run-refused')).toBeTruthy();
    expect((screen.getByTestId('step-run') as HTMLButtonElement).disabled).toBe(true);
  });

  it('UIO-U-143 procedure: action button starts an automation once, with a proof when it needs one', async () => {
    const automation = 'a1a1a1a1-0000-4000-8000-000000000001';
    let needsStepUp = false;
    const setup = {
      item: alarm({ id: '0198f000-0000-7000-8000-000000000001' }),
      procedure: procedure([
        {
          id: 'start',
          kind: 'action' as const,
          label: 'Lock down',
          mandatory: true,
          parameters: { automation, parameters: { wing: 'B' } },
        },
      ]),
      routes: {
        'GET /api/v1/automations': () => [
          { id: automation, name: { default: 'Lock down', translations: {} }, mayStart: true, needsStepUp },
        ],
        'POST /api/v1/automations/{id}/start': () => ({ run: 'run-1' }),
        'POST /api/v1/auth/step-up': () => ({ stepUpToken: 'proof', expiresAt: '2026-12-09T10:00:00Z' }),
      },
    };
    const { h } = await openDetails(setup);
    const run = (await screen.findByTestId('step-run')) as HTMLButtonElement;
    await waitFor(() => expect(run.disabled).toBe(false));
    fireEvent.click(run);
    await waitFor(() => expect(posts(h, '/api/v1/alarms')[0]?.body).toEqual({ value: 'run-1' }));
    expect(posts(h, '/api/v1/automations').map((r) => [r.url.pathname, r.body])).toEqual([
      [
        `/api/v1/automations/${automation}/start`,
        { parameters: { wing: 'B' }, clientKey: '0198f000000070008000000000000001start' },
      ],
    ]);

    cleanup();
    needsStepUp = true;
    const second = await openDetails(setup);
    const again = (await screen.findByTestId('step-run')) as HTMLButtonElement;
    await waitFor(() => expect(again.disabled).toBe(false));
    fireEvent.click(again);
    expect(posts(second.h, '/api/v1/automations')).toEqual([]);
    const dialog = await screen.findByTestId('confirm-dialog');
    fireEvent.change(within(dialog).getByTestId('step-up-secret'), { target: { value: 'secret' } });
    fireEvent.click(within(dialog).getByTestId('dialog-confirm'));
    await waitFor(() =>
      expect((posts(second.h, '/api/v1/automations')[0]?.body as Record<string, unknown>)['stepUpToken']).toBe('proof'),
    );
  });

  it('UIO-U-143 an automation the operator may not start, or that is gone, is refused', async () => {
    await openDetails({
      procedure: procedure([
        { id: 'start', kind: 'action', label: 'Start', mandatory: false, parameters: { automation: 'gone' } },
      ]),
      routes: { 'GET /api/v1/automations': () => [] },
    });
    expect(await screen.findByTestId('step-run-refused')).toBeTruthy();
    expect((screen.getByTestId('step-run') as HTMLButtonElement).disabled).toBe(true);
  });

  it('UIO-U-050 procedure: wait step timer', async () => {
    const { h } = await openDetails({
      procedure: procedure([
        { id: 'wait', kind: 'wait', label: 'Wait for the guard', mandatory: true, parameters: { duration: 'PT1S' } },
      ]),
    });
    fireEvent.click(screen.getByTestId('step-wait-start'));
    expect(plain(screen.getByTestId('step-wait').textContent)).toBe('Wait 0:01');
    await waitFor(() => expect(posts(h)[0]?.body).toEqual({ value: 'waited' }), { timeout: 3000 });
    expect(screen.getByText('Wait over')).toBeTruthy();
  });

  it('UIO-U-051 mandatory steps block closing', async () => {
    const { h } = await openDetails({
      procedure: procedure([
        { id: 'look', kind: 'instruction', label: 'Look at the camera', mandatory: true },
        { id: 'extra', kind: 'instruction', label: 'Optional note', mandatory: false },
      ]),
    });
    fireEvent.click(screen.getByTestId('details-close'));
    const dialog = await screen.findByTestId('confirm-dialog');
    expect(plain(dialog.textContent)).toContain('Answer the mandatory procedure steps first: Look at the camera');
    expect((within(dialog).getByTestId('dialog-confirm') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(within(dialog).getByTestId('dialog-cancel'));
    fireEvent.click(screen.getAllByTestId('step-done')[0] as HTMLElement);
    fireEvent.click(screen.getByTestId('details-close'));
    const again = await screen.findByTestId('confirm-dialog');
    fireEvent.click(within(again).getByTestId('dialog-confirm'));
    await waitFor(() => expect(posts(h).some((r) => r.url.pathname === '/api/v1/alarms/al-1/close')).toBe(true));
  });

  it('UIO-U-052 timeline shows transitions, comments, answers chronologically', async () => {
    await openDetails({
      procedure: procedure([{ id: 'look', kind: 'instruction', label: 'Look at the camera', mandatory: false }]),
      timeline: [
        {
          time: '2026-12-09T10:05:00Z',
          recordId: 'r3',
          kind: 'alarm.procedureAnswered',
          actorUser: 'u-2',
          body: { step: 'look', answer: 'done' },
        },
        { time: '2026-12-09T10:00:00Z', recordId: 'r1', kind: 'alarm.raised', actorUser: null, body: null },
        {
          time: '2026-12-09T10:02:00Z',
          recordId: 'r2',
          kind: 'alarm.commented',
          actorUser: 'u-2',
          actorUserName: 'Sara',
          body: { text: 'On my way', workstation: 'WKS-7' },
        },
        { time: '2026-12-09T10:07:00Z', recordId: 'r4', kind: 'alarm.acknowledged', actorUser: 'u-2', body: null },
      ],
    });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(4));
    expect(screen.getAllByTestId('timeline-entry').map((e) => e.dataset['kind'])).toEqual([
      'alarm.raised',
      'alarm.commented',
      'alarm.procedureAnswered',
      'alarm.acknowledged',
    ]);
    const details = screen.getAllByTestId('timeline-detail').map((d) => plain(d.textContent));
    expect(details).toEqual(['On my way', 'Look at the camera: done']);
    await waitFor(() => expect(plain(screen.getAllByTestId('timeline-entry')[1]?.textContent)).toContain('by Sara'));
  });

  it('UIO-U-125 the timeline says in words what became of the messages about the alarm, and what a transition holds', async () => {
    const status = (n: number, body: object) => ({
      time: `2026-12-09T10:00:0${n}Z`,
      recordId: `n${n}`,
      kind: 'alarm.notificationStatus',
      actorUser: null,
      body: { alarmId: 'al-1', recipientLabel: '', channel: '', ...body },
    });
    const nobody = (n: number, error: string) => status(n, { status: 'nobodyReached', error });
    await openDetails({
      timeline: [
        entry(0, 'alarm.commented', 'active', { text: 'On my way', attachments: [] }),
        status(1, { recipientLabel: 'Sara', channel: 'email', status: 'sent' }),
        status(2, { recipientLabel: 'Sara', channel: 'sms', status: 'delivered' }),
        status(3, { recipientLabel: 'Omar', channel: 'email', status: 'failed', error: 'http 400' }),
        nobody(4, 'noRecipient'),
        nobody(5, 'noAddress'),
        nobody(6, 'noChannel'),
        nobody(7, 'notDelivered'),
        entry(8, 'alarm.escalated', 'active', { level: 2, step: 1, groups: [] }),
      ],
    });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(9));
    const said = screen
      .getAllByTestId('timeline-entry')
      .map((e) => [...e.children].slice(1).map((c) => plain(c.textContent)));
    expect(said).toEqual([
      ['Comment', 'On my way'],
      ['Message sent', 'Sara · E-mail'],
      ['Message received', 'Sara · SMS'],
      ['Message not delivered', 'Omar · E-mail'],
      ['The message reached nobody', 'Nobody is named to receive it'],
      ['The message reached nobody', 'Nobody named has an address for it'],
      ['The message reached nobody', 'No sending channel is set up for it'],
      ['The message reached nobody', 'Every attempt to send it failed'],
      ['Escalated', 'Escalated to level 2'],
    ]);
  });

  it('UIO-U-126 the timeline says when a quota makes a message wait or stops it', async () => {
    const status = (n: number, body: object) => ({
      time: `2026-12-09T10:00:0${n}Z`,
      recordId: `q${n}`,
      kind: 'alarm.notificationStatus',
      actorUser: null,
      body: { alarmId: 'al-1', recipientLabel: 'Sara', channel: 'sms', ...body },
    });
    await openDetails({
      timeline: [
        status(1, { status: 'held', error: 'quota' }),
        status(2, { status: 'failed', error: 'notifications.quota.exceeded' }),
      ],
    });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2));
    const said = screen
      .getAllByTestId('timeline-entry')
      .map((e) => [...e.children].slice(1).map((c) => plain(c.textContent)));
    expect(said).toEqual([
      ['Message waits', 'Sara · SMS · The quota of the channel is used up'],
      ['Message not delivered', 'Sara · SMS · The quota of the channel is used up'],
    ]);
  });

  it('UIO-U-117 the timeline names the actor and the workstation, an unknown user neutrally, never by id', async () => {
    const entry = { time: '2026-12-09T10:02:00Z', kind: 'alarm.commented', actorUser: 'u-2' };
    const { h } = await openDetails({
      item: alarm({ id: 'al-1', ownerUser: 'u-gone' }),
      timeline: [
        {
          ...entry,
          recordId: 'r1',
          actorUserName: 'Sara',
          actorWorkstationName: 'Desk 7',
          actorWorkstationVerified: true,
          body: { text: 'a', workstation: 'w-7' },
        },
        { ...entry, recordId: 'r2', actorUserName: null, body: { text: 'b', workstation: 'w-8' } },
      ],
    });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2));
    const [first, second] = screen.getAllByTestId('timeline-entry').map((e) => plain(e.textContent));
    expect(first).toContain('by Sara · workstation Desk 7');
    expect(first).not.toContain('w-7');
    expect(second).toContain('by Unknown user');
    expect(second).not.toMatch(/u-2|w-8|workstation/);
    expect(screen.getByTestId('details-owner').textContent).toBe('Unknown user');
    expect(h.server.requests.filter((r) => r.url.pathname.startsWith('/api/v1/users'))).toEqual([]);
  });

  it('UIO-U-120 a workstation name that no certificate proved shows as not verified', async () => {
    await openDetails({
      timeline: [
        {
          time: '2026-12-09T10:02:00Z',
          recordId: 'r1',
          kind: 'alarm.commented',
          actorUser: 'u-2',
          actorUserName: 'Sara',
          actorWorkstationName: 'OPS-PC-01',
          actorWorkstationVerified: false,
          body: { text: 'a', workstationName: 'OPS-PC-01' },
        },
      ],
    });
    expect(plain((await screen.findByTestId('timeline-entry')).textContent)).toContain(
      'by Sara · workstation OPS-PC-01 (not verified)',
    );
  });

  it('UIO-U-117 the owning group shows by name, an unknown one neutrally, never by id', async () => {
    const { h, item } = await openDetails({
      item: alarm({ id: 'al-1', ownerGroup: 'g-1', ownerGroupName: 'Night guards' }),
    });
    expect(screen.getByTestId('details-owner').textContent).toBe('Night guards');
    act(() => h.live.emitDelta('alarms', { ...item, ownerGroupName: null }, 2));
    await waitFor(() => expect(screen.getByTestId('details-owner').textContent).toBe('Unknown group'));
  });

  it('UIO-U-053 comment length limit', async () => {
    const { h } = await openDetails();
    const box = screen.getByTestId('comment-text');
    fireEvent.change(box, { target: { value: 'x'.repeat(2001) } });
    expect((screen.getByTestId('comment-send') as HTMLButtonElement).disabled).toBe(true);
    expect(plain(screen.getByTestId('comment-length').textContent)).toBe('At most 2000 characters');
    fireEvent.change(box, { target: { value: 'Guard sent' } });
    expect(plain(screen.getByTestId('comment-length').textContent)).toBe('10 / 2000');
    fireEvent.click(screen.getByTestId('comment-send'));
    await waitFor(() => expect(posts(h)[0]?.body).toEqual({ text: 'Guard sent' }));
    await waitFor(() => expect((box as HTMLTextAreaElement).value).toBe(''));
  });

  it('UIO-U-144 files are sent for the alarm and named in the comment, and are not sent twice', async () => {
    const urls: string[] = [];
    let answer = 201;
    class Xhr {
      status = 0;
      responseText = '';
      upload = {};
      onload?: () => void;
      open = (_method: string, url: string) => void urls.push(url);
      setRequestHeader = () => undefined;
      send = () => {
        this.status = answer;
        this.responseText = JSON.stringify(
          answer === 201 ? { id: `f${urls.length}` } : { status: answer, code: 'files.disk.full' },
        );
        this.onload?.();
      };
    }
    vi.stubGlobal('XMLHttpRequest', Xhr);
    try {
      let failing = false;
      const { h } = await openDetails({
        routes: {
          'POST /api/v1/alarms/{id}/comment': () => (failing ? problem(503, 'common.unavailable') : noContent()),
        },
      });
      const pick = (...files: File[]) =>
        fireEvent.change(screen.getByTestId('comment-file-picker'), { target: { files } });
      const listed = () => screen.queryByTestId('comment-files')?.textContent ?? '';
      const send = () => fireEvent.click(screen.getByTestId('comment-send'));
      const comments = () => posts(h).filter((r) => r.url.pathname.endsWith('/comment'));
      const file = (name: string, type = 'image/jpeg') => new File(['x'], name, { type });

      // What the server would not take is said before anything is sent.
      pick(file('door.jpg'), file('notes.txt', 'text/plain'), file('plan.pdf', 'application/pdf'));
      expect(listed()).toBe('door.jpgplan.pdf');
      expect(plain(screen.getByTestId('comment-files-refused').textContent)).toContain('notes.txt');
      expect((screen.getByTestId('comment-send') as HTMLButtonElement).disabled).toBe(true);
      expect(screen.getByTestId('comment-needs-text')).toBeTruthy();
      fireEvent.change(screen.getByTestId('comment-text'), { target: { value: 'Photo of the door' } });

      // A file that cannot be sent keeps the comment and the files.
      answer = 503;
      send();
      await waitFor(() => expect((screen.getByTestId('comment-send') as HTMLButtonElement).disabled).toBe(false));
      expect([comments().length, listed()]).toEqual([0, 'door.jpgplan.pdf']);

      // Neither does a comment that fails lose them; the files are there already and are not sent again.
      answer = 201;
      failing = true;
      urls.length = 0;
      send();
      await waitFor(() => expect(comments()).toHaveLength(1));
      await waitFor(() => expect((screen.getByTestId('comment-send') as HTMLButtonElement).disabled).toBe(false));
      expect(urls).toEqual([
        expect.stringContaining('entityId=al-1'),
        expect.stringContaining('category=alarm.attachment'),
      ]);
      failing = false;
      send();
      await waitFor(() => expect(listed()).toBe(''));
      expect(urls).toHaveLength(2);
      expect(comments().at(-1)?.body).toEqual({ text: 'Photo of the door', attachments: ['f1', 'f2'] });

      // At most ten.
      pick(...Array.from({ length: 11 }, (_, n) => file(`${n}.jpg`)));
      expect(screen.getAllByTestId('comment-file-remove')).toHaveLength(10);
      expect(plain(screen.getByTestId('comment-files-refused').textContent)).toContain('At most 10');
      expect((screen.getByTestId('comment-attach') as HTMLButtonElement).disabled).toBe(true);
      fireEvent.click(screen.getAllByTestId('comment-file-remove')[0] as HTMLElement);
      expect(listed().startsWith('1.jpg')).toBe(true);
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it('UIO-U-145 the timeline shows a picture in place, saves every file and says when one is gone', async () => {
    const create = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:one');
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockReturnValue(undefined);
    try {
      const { h } = await openDetails({
        timeline: [entry(0, 'alarm.commented', 'active', { text: 'See', attachments: ['pic', 'doc', 'old'] })],
        routes: {
          'GET /api/v1/files/{id}': ({ params }) =>
            params['id'] === 'old'
              ? problem(404, 'files.file.not_found')
              : params['id'] === 'pic'
                ? { id: 'pic', name: 'door.jpg', contentType: 'image/jpeg' }
                : { id: 'doc', name: 'plan.pdf', contentType: 'application/pdf' },
          'GET /api/v1/files/{id}/content': () => new Response('x', { headers: { 'Content-Type': 'image/jpeg' } }),
        },
      });
      await waitFor(() =>
        expect(screen.getAllByTestId('timeline-file-name').map((n) => n.textContent)).toEqual(['door.jpg', 'plan.pdf']),
      );
      await screen.findByTestId('timeline-file-gone');
      // Nothing is read before it is asked for: each reading is recorded.
      expect(h.server.requests.some((r) => r.url.pathname.endsWith('/content'))).toBe(false);

      fireEvent.click(screen.getByTestId('timeline-file-show'));
      expect((await screen.findByTestId('timeline-file-picture')).getAttribute('alt')).toBe('door.jpg');
      fireEvent.click(screen.getByTestId('timeline-file-show'));
      expect(screen.queryByTestId('timeline-file-picture')).toBeNull();
      expect(revoke).toHaveBeenCalledWith('blob:one');

      fireEvent.click(screen.getAllByTestId('timeline-file-save')[1] as HTMLElement);
      await waitFor(() => expect(click).toHaveBeenCalledTimes(1));
      expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('plan.pdf');
      expect(
        (await axe.run(screen.getByTestId('alarm-timeline'), { rules: { 'color-contrast': { enabled: false } } }))
          .violations,
      ).toEqual([]);
    } finally {
      create.mockRestore();
      revoke.mockRestore();
      click.mockRestore();
    }
  });

  it('UIO-U-054 take ownership', async () => {
    const { h, item } = await openDetails();
    fireEvent.click(screen.getByTestId('details-take'));
    await waitFor(() => expect(posts(h).map((r) => r.url.pathname)).toEqual(['/api/v1/alarms/al-1/take']));
    act(() => h.live.emitDelta('alarms', { ...item, ownerUser: 'user-1', ownerUserName: 'Sara' }, 2));
    await waitFor(() => expect(screen.queryByTestId('details-take')).toBeNull());
    await waitFor(() => expect(screen.getByTestId('details-owner').textContent).toBe('Sara'));
  });

  it('UIO-U-040 transfer dialog with user/group picker', async () => {
    const { h } = await openDetails({
      routes: {
        'GET /api/v1/users': () => ({ items: [{ id: 'u-7', login: 'omar', displayName: 'Omar' }], nextCursor: null }),
        'GET /api/v1/user-groups': () => ({ items: [{ id: 'g-1', name: 'Night shift' }], nextCursor: null }),
      },
    });
    fireEvent.click(screen.getByTestId('details-transfer'));
    const dialog = await screen.findByTestId('confirm-dialog');
    expect((within(dialog).getByTestId('dialog-confirm') as HTMLButtonElement).disabled).toBe(true);
    await within(dialog).findByRole('option', { name: 'Omar' });
    fireEvent.click(within(dialog).getByRole('radio', { name: 'Group' }));
    await within(dialog).findByRole('option', { name: 'Night shift' });
    fireEvent.change(within(dialog).getByTestId('transfer-target'), { target: { value: 'g-1' } });
    fireEvent.change(within(dialog).getByTestId('transfer-message'), { target: { value: 'Please check' } });
    fireEvent.click(within(dialog).getByTestId('dialog-confirm'));
    await waitFor(() =>
      expect(posts(h).map((r) => [r.url.pathname, r.body])).toEqual([
        ['/api/v1/alarms/al-1/transfer', { group: 'g-1', message: 'Please check' }],
      ]),
    );
  });

  it('UIO-U-041 shelve requires reason and duration ≤ permission max', async () => {
    const { h } = await openDetails({
      routes: {
        'POST /api/v1/alarms/{id}/shelve': () => problem(400, 'alarms.shelve.too_long', { args: { max: 'PT1H' } }),
      },
    });
    fireEvent.click(screen.getByTestId('details-shelve'));
    const dialog = await screen.findByTestId('confirm-dialog');
    const confirm = within(dialog).getByTestId('dialog-confirm') as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(dialog).getByTestId('shelve-duration'), { target: { value: '240' } });
    fireEvent.change(within(dialog).getByTestId('shelve-reason'), { target: { value: 'Maintenance' } });
    expect(confirm.disabled).toBe(false);
    fireEvent.click(confirm);
    await waitFor(() => expect(posts(h)[0]?.body).toEqual({ durationSeconds: 14_400, reason: 'Maintenance' }));
    // The server enforces the maximum; its refusal is shown.
    expect(
      await screen.findByText((text) => plain(text).includes('The shelving duration exceeds what you are allowed.')),
    ).toBeTruthy();
  });

  it('UIO-U-042 close requires report when the rule demands', async () => {
    let calls = 0;
    const { h } = await openDetails({
      routes: {
        'POST /api/v1/alarms/{id}/close': () => {
          calls += 1;
          return calls === 1 ? problem(400, 'alarms.close.report_required') : noContent();
        },
      },
    });
    fireEvent.click(screen.getByTestId('details-close'));
    fireEvent.click(within(await screen.findByTestId('confirm-dialog')).getByTestId('dialog-confirm'));
    await waitFor(() => expect(calls).toBe(1));
    const dialog = await screen.findByTestId('confirm-dialog');
    await within(dialog).findByText('Report (required)');
    const confirm = within(dialog).getByTestId('dialog-confirm') as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);
    fireEvent.change(within(dialog).getByTestId('close-report'), { target: { value: 'Wind opened the door' } });
    fireEvent.click(confirm);
    await waitFor(() => expect(posts(h)[1]?.body).toEqual({ report: 'Wind opened the door' }));
  });

  it('UIO-U-063 alarm title translated with arguments', async () => {
    await openDetails({
      item: alarm({ id: 'al-1', titleKey: 'capabilities.openable.alarms.forced.title', titleArgs: { door: 'North' } }),
      typesBundle: { capabilities: { openable: { alarms: { forced: { title: 'Door {door} forced open' } } } } },
    });
    expect(plain(screen.getByTestId('details-title').textContent)).toBe('Door North forced open');
    expect(plain(screen.getByTestId('alarm-title').textContent)).toBe('Door North forced open');
  });

  it('UIO-U-063 rule-name title from the server key', async () => {
    await openDetails({ item: alarm({ id: 'al-1', titleKey: 'alarms.title', titleArgs: { name: 'Door forced' } }) });
    expect(plain(screen.getByTestId('details-title').textContent)).toBe('Door forced');
  });

  it('UIO-U-064 personal data masked in alarm details without permission', async () => {
    await openDetails({
      timeline: [
        {
          time: '2026-12-09T10:00:00Z',
          recordId: 'r1',
          kind: 'alarm.raised',
          actorUser: null,
          body: { payload: { cardholder: '***', door: 'North' }, masked: true, personalDataFields: ['cardholder'] },
        },
      ],
    });
    const payload = await screen.findByTestId('timeline-payload');
    expect(plain(payload.textContent)).toBe('cardholder: Personal data hidden · door: North');
    expect(payload.textContent).not.toContain('***');
  });

  it('UIO-U-065 console keyboard navigation (up/down, Enter, A)', async () => {
    const h = await renderOperation({
      signedIn: true,
      extensions: [alarmsExtension],
      initialEntries: ['/explore'],
      routes: {
        'GET /api/v1/alarms/{id}': ({ params }) => ({ alarm: alarm({ id: params['id'] ?? '' }), timeline: [] }),
        'POST /api/v1/alarms/{id}/acknowledge': noContent,
      },
    });
    await screen.findByTestId('alarm-console');
    await waitFor(() => expect(h.live.subscriptions.get('alarms')).toBeDefined());
    act(() =>
      h.live.emitSnapshot(
        'alarms',
        [
          alarm({ id: 'k1', priority: 10, band: 'critical' }),
          alarm({ id: 'k2', priority: 20, band: 'critical' }),
          alarm({ id: 'k3', priority: 30, band: 'critical' }),
        ],
        1,
      ),
    );
    const list = screen.getByTestId('alarm-list');
    const focused = () =>
      screen.getAllByTestId('alarm-row').find((r) => r.dataset['focused'] === 'true')?.dataset['alarm'];
    await waitFor(() => expect(focused()).toBe('k1'));
    fireEvent.keyDown(list, { key: 'ArrowDown' });
    fireEvent.keyDown(list, { key: 'ArrowDown' });
    expect(focused()).toBe('k3');
    fireEvent.keyDown(list, { key: 'ArrowUp' });
    expect(focused()).toBe('k2');
    fireEvent.keyDown(list, { key: 'Enter' });
    expect((await screen.findByTestId('alarm-details')).dataset['alarm']).toBe('k2');
    fireEvent.keyDown(list, { key: 'a' });
    await waitFor(() =>
      expect(
        h.server.requests
          .filter((r) => r.method === 'POST' && r.url.pathname.startsWith('/api/v1/alarms'))
          .map((r) => r.url.pathname),
      ).toEqual(['/api/v1/alarms/k1/acknowledge']),
    );
  });

  it('UIO-U-068 alarm resolved while open → details update live', async () => {
    const { h, item } = await openDetails();
    expect(screen.getByTestId('details-state').textContent).toBe('Active');
    const reads = () => h.server.requests.filter((r) => r.url.pathname === '/api/v1/alarms/al-1').length;
    const before = reads();
    act(() => h.live.emitDelta('alarms', { ...item, state: 'activeResolved', conditionActive: false }, 2));
    await waitFor(() => expect(screen.getByTestId('details-state').textContent).toBe('Active, resolved'));
    // The timeline is read again for the new entries.
    await waitFor(() => expect(reads()).toBeGreaterThan(before));
  });

  it('UIO-U-069 escalation entries appear in timeline', async () => {
    const { h, item } = await openDetails({
      timeline: [
        { time: '2026-12-09T10:00:00Z', recordId: 'r1', kind: 'alarm.raised', actorUser: null, body: null },
        { time: '2026-12-09T10:15:00Z', recordId: 'r2', kind: 'alarm.escalated', actorUser: null, body: { level: 2 } },
      ],
    });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2));
    expect(plain(screen.getAllByTestId('timeline-detail')[0]?.textContent)).toBe('Escalated to level 2');
    act(() => h.live.emitDelta('alarms', { ...item, escalationLevel: 2 }, 2));
    await waitFor(() => expect(plain(screen.getByTestId('details-escalation').textContent)).toBe('Escalation level 2'));
  });

  it('UIO-U-070 accessibility checks (axe) on console and details', async () => {
    await openDetails({
      item: alarm({ id: 'al-a11y', priority: 20, band: 'critical' }),
      timeline: [
        {
          time: '2026-12-09T10:00:00Z',
          recordId: 'r1',
          kind: 'alarm.raised',
          actorUser: null,
          actorSession: null,
          clientKind: null,
          body: {},
        },
      ],
      procedure: procedure([
        { id: 'look', kind: 'instruction', label: 'Look at the camera', mandatory: true },
        { id: 'check', kind: 'checklist', label: 'Check', mandatory: false, parameters: { items: ['Door', 'Lock'] } },
        { id: 'badge', kind: 'input', label: 'Badge number', mandatory: false, parameters: { type: 'number' } },
      ]),
    });
    await screen.findAllByTestId('procedure-step');
    for (const target of [screen.getByTestId('alarm-console'), screen.getByTestId('alarm-details')]) {
      const results = await axe.run(target, { rules: { 'color-contrast': { enabled: false } } });
      const serious = results.violations
        .filter((v) => v.impact === 'serious' || v.impact === 'critical')
        .map((v) => `${v.id}: ${v.nodes.map((n) => n.target.join(' ')).join(', ')}`);
      expect(serious).toEqual([]);
    }
  });

  it('UIO-U-127 a message that is sent while the details are open appears', async () => {
    const { history, item, routes } = lateHistory();
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      await openDetails({ item, routes });
      await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(1));
      history.entries.push({
        ...entry(1, 'alarm.notificationStatus', 'active'),
        body: { status: 'sent', channel: 'email', recipientLabel: 'Olga One' },
      });
      await vi.advanceTimersByTimeAsync(messagesInterval);
      await waitFor(() => expect(screen.getByText(/Olga One/)).toBeTruthy());
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-104 the history lags behind a live change: read again until the entry is there', async () => {
    const { history, item, routes } = lateHistory();
    const { h } = await openDetails({ item, routes });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(1));
    const before = history.reads;
    act(() => h.live.emitDelta('alarms', { ...item, state: 'acknowledged' }, 2));
    // The first answer after the change does not hold the entry yet.
    await waitFor(() => expect(history.reads).toBeGreaterThan(before));
    expect(screen.getAllByTestId('timeline-entry')).toHaveLength(1);
    history.entries.push(entry(1, 'alarm.acknowledged', 'acknowledged'));
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2), { timeout: 3000 });
    const settled = history.reads;
    await sleep(1200);
    expect(history.reads).toBe(settled);
    expect(screen.queryByTestId('timeline-behind')).toBeNull();
  });

  it('UIO-U-105 history still behind at the bound: said so, read again on request, not for a closed panel', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const { history, item, routes } = lateHistory();
      const { h } = await openDetails({ item, routes });
      await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(1));
      act(() => h.live.emitDelta('alarms', { ...item, state: 'acknowledged' }, 2));
      // Step by step: each read has to be answered before the next pause starts.
      const pass = async (seconds: number) => {
        for (let i = 0; i < seconds * 4; i += 1) {
          await act(() => vi.advanceTimersByTimeAsync(250));
        }
      };
      await pass(15);
      expect(screen.getByTestId('timeline-behind').textContent).toContain('The history may be incomplete.');
      const atBound = history.reads;
      await pass(30);
      expect(history.reads).toBe(atBound);
      history.entries.push(entry(1, 'alarm.acknowledged', 'acknowledged'));
      fireEvent.click(screen.getByTestId('timeline-reload'));
      await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2));
      expect(screen.queryByTestId('timeline-behind')).toBeNull();
      // Behind again, then the panel is closed: nothing more is asked.
      act(() => h.live.emitDelta('alarms', { ...item, state: 'shelved' }, 3));
      fireEvent.click(screen.getByTestId('details-dismiss'));
      await act(() => vi.advanceTimersByTimeAsync(100));
      const closed = history.reads;
      await pass(30);
      expect(history.reads).toBe(closed);
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-106 own comment: read again until it is in the history, also when a colleague comments meanwhile', async () => {
    const { history, item, routes } = lateHistory();
    await openDetails({ item, routes });
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(1));
    const before = history.reads;
    fireEvent.change(screen.getByTestId('comment-text'), { target: { value: 'Guard sent' } });
    fireEvent.click(screen.getByTestId('comment-send'));
    await waitFor(() => expect(history.reads).toBeGreaterThan(before));
    // A colleague comments at the same moment: theirs is not the one that is waited for.
    const by = (n: number, user: string, text: string) => ({
      ...entry(n, 'alarm.commented', 'active', { text }),
      actorUser: user,
    });
    history.entries.push(by(1, 'user-2', 'Seen'));
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(2), { timeout: 3000 });
    history.entries.push(by(2, 'user-1', 'Guard sent'));
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(3), { timeout: 3000 });
  });

  const rights = {
    acknowledge: true,
    comment: true,
    transfer: true,
    shelve: true,
    maxShelveSeconds: 86_400,
    close: true,
    closeWithoutReport: true,
  };
  const withRights = (given: Partial<typeof rights>, item = alarm({ id: 'al-1' }), more: object = {}) => ({
    item,
    routes: {
      'GET /api/v1/alarms/{id}': () => ({ alarm: item, rights: { ...rights, ...given }, timeline: [], ...more }),
    } satisfies Record<string, Handler>,
  });

  it('UIO-U-129 what the person may not do to the alarm is disabled and says why', async () => {
    const procedure: Procedure = {
      id: 'p-1',
      name: { default: 'Forced door', translations: {} },
      version: 1,
      steps: [
        {
          id: 'look',
          kind: 'instruction',
          label: { default: 'Look', translations: {} },
          mandatory: true,
          parameters: null,
          branches: null,
        },
      ],
    };
    const { h, details } = await openDetails(
      withRights({ acknowledge: false, comment: false, transfer: false, close: false }, undefined, {
        procedure,
        procedureAnswers: {},
      }),
    );
    const disabled = (id: string) => within(details).getByTestId(id).matches(':disabled');

    const refused = await within(details).findByTestId('details-refused');
    expect(plain(refused.textContent)).toBe(
      'You do not have the right to do this on this alarm: Acknowledge, Take ownership, Transfer, and Close.',
    );
    expect(['acknowledge', 'take', 'transfer', 'shelve', 'close'].map((key) => disabled(`details-${key}`))).toEqual([
      true,
      true,
      true,
      false,
      true,
    ]);
    expect(within(details).getByTestId('details-close').getAttribute('aria-describedby')).toBe(refused.id);
    expect(disabled('comment-text')).toBe(true);
    expect(within(details).getByTestId('comment-refused').textContent).toContain('comment on this alarm');
    expect(within(details).getByTestId('steps-refused')).toBeTruthy();
    const steps = within(details).getByTestId('steps-refused').parentElement?.querySelectorAll('fieldset button');
    expect(steps?.length).toBeGreaterThan(0);
    expect([...(steps ?? [])].every((b) => b.closest('fieldset')?.disabled)).toBe(true);
    expect(h.server.requests.filter((r) => r.method === 'POST' && r.url.pathname.includes('/alarms/'))).toEqual([]);
    expect((await axe.run(details)).violations).toEqual([]);
  });

  it('UIO-U-130 with every right nothing is disabled, and the shelving is offered as long as it is allowed', async () => {
    const { details } = await openDetails(withRights({ maxShelveSeconds: 5_400 }));
    await waitFor(() => expect(within(details).queryByTestId('details-refused')).toBeNull());
    expect(within(details).queryByTestId('comment-refused')).toBeNull();

    fireEvent.click(within(details).getByTestId('details-shelve'));
    const durations = async () =>
      within(await screen.findByTestId('shelve-duration'))
        .getAllByRole('option')
        .map((o) => Number((o as HTMLOptionElement).value));
    await waitFor(async () => expect(await durations()).toEqual([15, 60, 90]));
    expect(shelveChoices(undefined)).toEqual([15, 60, 240, 480, 1440]);
    expect(shelveChoices(86_400)).toEqual([15, 60, 240, 480, 1440]);
    expect(shelveChoices(604_800)).toEqual([15, 60, 240, 480, 1440]);
    expect(shelveChoices(600)).toEqual([10]);
    expect(shelveChoices(0)).toEqual([]);
  });

  it('UIO-U-133 while the rights are being read nothing is disabled and nothing is said about them', async () => {
    let answer: () => void = () => undefined;
    const read = new Promise<void>((resolve) => {
      answer = resolve;
    });
    const given = withRights({ comment: false, transfer: false });
    const { details } = await openDetails({
      ...given,
      routes: { 'GET /api/v1/alarms/{id}': () => read.then(given.routes['GET /api/v1/alarms/{id}']) },
    });
    const transfer = within(details).getByTestId<HTMLButtonElement>('details-transfer');
    expect(transfer.disabled).toBe(false);
    expect(within(details).getByTestId<HTMLTextAreaElement>('comment-text').disabled).toBe(false);
    expect(details.textContent).not.toContain('You do not have the right');

    act(() => answer());
    await within(details).findByTestId('details-refused');
    expect(transfer.disabled).toBe(true);
  });
});
