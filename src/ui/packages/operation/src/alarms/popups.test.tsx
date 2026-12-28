import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { automationsExtension } from '../automations/extension.tsx';
import type { OperationPlatform } from '../platform.ts';
import { decodePopup, kioskCloseMs } from '../shell/popups.tsx';
import { device, loc } from '../test-support/fixtures.ts';
import { renderOperation, type Handler } from '../test-support/harness.tsx';
import { alarmsExtension } from './extension.tsx';
import type { AlarmItem } from './model.ts';
import { alarm, windowBus } from './test-utils.ts';

const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: [loc('loc-a', null, 'Campus')], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/devices/{id}': ({ params }) => device(params['id'] ?? '', 'Front door'),
  'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
  'GET /api/v1/automation-tasks': () => [],
  'GET /api/v1/alarms/{id}': ({ params }) => ({ alarm: named(params['id'] ?? '', 'low', 700), timeline: [] }),
};

const named = (id: string, band = 'medium', priority = 400, extra: Partial<AlarmItem> = {}) =>
  alarm({ id, band, priority, titleKey: 'alarms.title', titleArgs: { name: `Alarm ${id}` }, ...extra });

const plain = (node: Element | null | undefined) => (node?.textContent ?? '').replace(/[\u2066-\u2069]/g, '');

async function start(
  options: {
    platform?: Partial<OperationPlatform>;
    layout?: 'full' | 'panel';
    tasks?: unknown[];
    may?: string[];
    routes?: Record<string, Handler>;
  } = {},
) {
  // The details of an alarm do not open by themselves here: the cards are what is tested.
  const h = await renderOperation({
    signedIn: true,
    extensions: [automationsExtension, alarmsExtension],
    initialEntries: ['/explore'],
    routes: {
      ...routes,
      ...options.routes,
      'GET /api/v1/me/permissions': () => ({ permissions: options.may ?? [] }),
      ...(options.tasks === undefined ? {} : { 'GET /api/v1/automation-tasks': () => options.tasks ?? [] }),
    },
    storage: { 'wp.user-1.alarms.popupBand': '"critical"' },
    ...(options.platform === undefined ? {} : { platform: options.platform }),
    ...(options.layout === undefined ? {} : { layout: options.layout }),
  });
  await waitFor(() => expect(h.live.subscriptions.get('alarms')).toBeDefined());
  let sequence = 10;
  const item = (id: string, occasion = 'raised', extra: object = {}) => ({
    kind: 'alarm',
    id,
    occasion,
    removed: false,
    restored: false,
    ...extra,
  });
  return {
    ...h,
    item,
    alarms: (items: AlarmItem[]) => act(() => h.live.emitSnapshot('alarms', items, 1)),
    alarm: (changed: AlarmItem) => act(() => h.live.emitDelta('alarms', changed, sequence++)),
    open: (...items: object[]) => act(() => h.live.emitSnapshot('popups', items, 1)),
    popup: (id: string, occasion?: string, extra?: object) =>
      act(() => h.live.emitDelta('popups', item(id, occasion, extra), sequence++)),
  };
}

const cards = () => screen.queryAllByTestId('alarm-popup');
const titles = () => cards().map((card) => plain(card.querySelector('p')));
const area = () => screen.getByTestId('popups');

afterEach(() => {
  vi.useRealTimers();
});

describe('what comes up on the screen', () => {
  it('UIO-U-166 an alarm for this person comes up with its text, priority and device, and opens from the card', async () => {
    const h = await start();
    h.alarms([named('old'), named('a1', 'high', 150)]);
    h.open(h.item('old'));
    expect(cards()).toHaveLength(0); // Open before the page was loaded.
    const focused = document.activeElement;
    h.popup('a1');
    await waitFor(() => expect(titles()).toEqual(['Alarm a1']));
    const card = cards()[0] as HTMLElement;
    await within(card).findByText('Front door');
    expect(plain(card)).toContain('High');
    expect(document.activeElement).toBe(focused);
    expect((await axe.run(area(), { rules: { 'color-contrast': { enabled: false } } })).violations).toEqual([]);

    fireEvent.click(within(card).getByRole('button', { name: 'Open the alarm' }));
    expect(plain(await screen.findByTestId('details-title'))).toContain('Alarm a1');
    expect(cards()).toHaveLength(0);
  });

  it('UIO-U-167 a card goes when the alarm is acknowledged, and one closed here comes again for another occasion only', async () => {
    const h = await start();
    h.alarms([named('a1'), named('a2')]);
    h.open();
    h.popup('a1');
    h.popup('a2');
    await waitFor(() => expect(cards()).toHaveLength(2));
    h.popup('a1', 'raised', { removed: true });
    await waitFor(() => expect(titles()).toEqual(['Alarm a2']));

    fireEvent.click(screen.getByRole('button', { name: /^Close: /u }));
    expect(cards()).toHaveLength(0);
    // The connection was away: what was closed stays closed, what was missed comes, what is older than the node does not.
    h.alarms([named('a2'), named('a3'), named('a4')]);
    h.open(h.item('a2'), h.item('a3'), h.item('a4', 'raised', { restored: true }));
    await waitFor(() => expect(titles()).toEqual(['Alarm a3']));
    // The node started again and has it as an old one: it was here, it stays.
    h.open(h.item('a2', 'raised', { restored: true }), h.item('a3', 'raised', { restored: true }));
    expect(titles()).toEqual(['Alarm a3']);
    h.popup('a2', 'escalated1');
    await waitFor(() => expect(cards()).toHaveLength(2));
  });

  it('UIO-U-168 the three most urgent have a card, the others are counted by band', async () => {
    const h = await start();
    const many = Array.from({ length: 300 }, (_, i) => named(`m${i}`));
    h.alarms([
      ...many,
      named('h1', 'high', 200),
      named('h2', 'high', 210),
      named('h3', 'high', 220),
      named('c', 'critical', 1),
    ]);
    h.open();
    act(() => {
      for (const { id } of many) {
        h.live.emitDelta('popups', h.item(id), 20);
      }
    });
    await waitFor(() => expect(cards()).toHaveLength(3));
    for (const id of ['h1', 'h2', 'h3']) {
      h.popup(id);
    }
    await waitFor(() => expect(titles()).toEqual(['Alarm h1', 'Alarm h2', 'Alarm h3']));
    h.popup('c');
    await waitFor(() => expect(titles()).toEqual(['Alarm c', 'Alarm h1', 'Alarm h2']));
    const more = screen.getByTestId('alarm-popups-more');
    expect(plain(within(more).getByRole('link'))).toBe('301 more alarms');
    expect(within(more).getAllByRole('listitem').map(plain)).toEqual(['High: 1', 'Medium: 300']);

    fireEvent.click(within(more).getByRole('button', { name: 'Close all' }));
    expect(cards()).toHaveLength(0);
    expect(screen.queryByTestId('alarm-popups-more')).toBeNull();
  });

  it('UIO-U-169 a screen reader hears each once: the highest band at once, the others politely', async () => {
    const h = await start();
    h.alarms([named('a1'), named('c', 'critical', 1), named('a2')]);
    h.open();
    const said = () => ['alert', 'status'].map((role) => plain(within(area()).queryByRole(role)).trim());
    h.popup('a1');
    await waitFor(() => expect(said()).toEqual(['', 'Medium alarm: Alarm a1']));
    h.popup('c');
    await waitFor(() => expect(said()).toEqual(['Critical alarm: Alarm c', '']));
    // The same alarm changes: nothing is said again.
    h.alarm(named('a1', 'medium', 400, { count: 2 }));
    await act(() => new Promise((resolve) => setTimeout(resolve, 40)));
    expect(said()).toEqual(['Critical alarm: Alarm c', '']);
  });

  it('UIO-U-170 a question to the operator stands above the alarms, and a panel window shows neither', async () => {
    const task = {
      run: 'r1',
      number: 1,
      automationId: 'x',
      automationName: { default: 'Gate', translations: {} },
      kind: 'confirm',
    };
    const h = await start({
      tasks: [
        {
          ...task,
          text: { default: 'Open?', translations: {} },
          options: [],
          deviceId: null,
          alarmId: null,
          until: '2026-12-09T11:00:00Z',
        },
      ],
      may: ['automations.answer'],
    });
    h.alarms([named('a1')]);
    h.open();
    h.popup('a1');
    await waitFor(() => expect(cards()).toHaveLength(1));
    const question = await within(area()).findByRole('link', { name: /An automation asks/u });
    expect(question.compareDocumentPosition(cards()[0] as Node) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(plain(question)).toBe('An automation asks: Open?');
    // Where it is answered it covers nothing.
    fireEvent.click(question);
    await waitFor(() => expect(within(area()).queryByRole('link')).toBeNull());
    expect(cards()).toHaveLength(1);
    h.unmount();

    const panel = await start({ layout: 'panel' });
    expect(panel.live.subscriptions.get('popups')).toBeUndefined();
    expect(screen.queryByTestId('popups')).toBeNull();
  });

  it('UIO-U-171 in kiosk mode a card goes by itself after a minute; elsewhere it stays', async () => {
    for (const kiosk of [true, false]) {
      const h = await start({ platform: { kind: 'desktop', kiosk } });
      h.alarms([named('a1')]);
      h.open();
      await act(() => new Promise((resolve) => setTimeout(resolve, 40)));
      vi.useFakeTimers();
      h.popup('a1');
      expect(cards()).toHaveLength(1);
      act(() => vi.advanceTimersByTime(kioskCloseMs - 1));
      expect(cards()).toHaveLength(1);
      act(() => vi.advanceTimersByTime(1));
      expect(cards()).toHaveLength(kiosk ? 0 : 1);
      vi.useRealTimers();
      h.unmount();
    }
  });

  it('UIO-U-174 a card closed or opened in one window goes in the other windows of the same person', async () => {
    const windowChannel = windowBus();
    const main = await start({ platform: { windowChannel } });
    const second = await start({ platform: { windowChannel } });
    const inWindow = (h: typeof main) => within(h.container).queryAllByTestId('alarm-popup');
    for (const h of [main, second]) {
      h.alarms([named('a1'), named('a2'), named('a3')]);
      h.open();
      h.popup('a1');
      h.popup('a2');
    }
    await waitFor(() => expect([inWindow(main).length, inWindow(second).length]).toEqual([2, 2]));
    fireEvent.click(within(main.container).getByRole('button', { name: /^Close: .*a1/u }));
    expect([inWindow(main).length, inWindow(second).length]).toEqual([1, 1]);
    fireEvent.click(within(second.container).getByRole('button', { name: 'Open the alarm' }));
    expect([inWindow(main).length, inWindow(second).length]).toEqual([0, 0]);

    // Closed here before the other window hears of it.
    main.popup('a3');
    fireEvent.click(await within(main.container).findByRole('button', { name: /^Close: .*a3/u }));
    second.popup('a3');
    expect(inWindow(second)).toHaveLength(0);

    // Somebody else at the same browser is not concerned.
    second.popup('a1', 'escalated1');
    await waitFor(() => expect(inWindow(second)).toHaveLength(1));
    act(() => windowChannel().postMessage({ user: 'somebody-else', closed: ['alarm/a1/escalated1'] }));
    expect(inWindow(second)).toHaveLength(1);
  });

  it('UIO-U-173 the timeline says for how many sessions it was, and an older record is read as before', async () => {
    const entry = (id: string, detail: object) => ({
      time: '2026-12-09T10:00:00Z',
      recordId: id,
      kind: 'alarm.actionExecuted',
      actorUser: null,
      body: { count: 1, detail, priority: 400, state: 'active', workstation: null, workstationName: null },
    });
    const done = { action: 0, kind: 'popup', on: 'raised', outcome: 'succeeded' };
    const h = await start({
      routes: {
        'GET /api/v1/alarms/{id}': () => ({
          alarm: named('a1'),
          timeline: [entry('1', { ...done, sessions: 2 }), entry('2', { ...done, sessions: 0 }), entry('3', done)],
        }),
      },
    });
    h.alarms([named('a1')]);
    h.open();
    h.popup('a1');
    fireEvent.click(await screen.findByRole('button', { name: 'Open the alarm' }));
    await waitFor(() => expect(screen.getAllByTestId('timeline-entry')).toHaveLength(3));
    const [two, nobody, old] = screen.getAllByTestId('timeline-entry').map(plain);
    expect(two).toContain('Pop-up for 2 signed-in sessions');
    expect(nobody).toContain('Pop-up: nobody it is for was signed in');
    expect(old).not.toContain('Pop-up');
  });

  it('UIO-U-172 an alarm that is closed already is read for its card', async () => {
    const h = await start();
    h.alarms([]);
    h.open();
    h.popup('gone', 'closed');
    await waitFor(() => expect(titles()).toEqual(['Alarm gone']));
    expect(decodePopup(['alarm', 'x', 'raised', false, true])).toEqual({
      kind: 'alarm',
      id: 'x',
      occasion: 'raised',
      removed: false,
      restored: true,
    });
  });
});
