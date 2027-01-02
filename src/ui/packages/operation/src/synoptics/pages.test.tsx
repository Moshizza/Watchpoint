import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { ProblemToast } from '@watchpoint/ui';
import Konva from 'konva';
import { describe, expect, it, vi } from 'vitest';
import { alarmsExtension } from '../alarms/extension.tsx';
import { alarm } from '../alarms/test-utils.ts';
import { problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { synopticsExtension } from './extension.tsx';

const document = (name: string) => ({
  schemaVersion: 1,
  id: 'p1',
  kind: 'plan',
  name: { en: name },
  canvas: { width: 100, height: 100 },
  layers: [{ id: 'l', name: {} }],
  elements: [
    { id: 'e', type: 'device', layer: 'l', device: 'd1', label: { en: 'Front door' } },
    { id: 'b', type: 'commandButton', layer: 'l', device: 'd1', command: 'lock.unlock', text: { en: 'Unlock' } },
    { id: 'v', type: 'value', layer: 'l', device: 'd1', property: 'a.b', label: { en: 'Temperature' } },
    {
      id: 'z',
      type: 'zone',
      layer: 'l',
      location: 'loc-1',
      label: { en: 'Hall' },
      points: [
        [0, 0],
        [9, 0],
        [9, 9],
      ],
    },
  ],
});

let reads = 0;
const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
  'GET /api/v1/synoptics': () => ({ items: [{ id: 'p1', name: { en: 'Ground floor' } }], nextCursor: null }),
  'GET /api/v1/synoptics/{id}': () => {
    reads += 1;
    return { version: reads, document: document(`Ground floor ${String(reads)}`) };
  },
};

const open = (path: string, extra: Record<string, Handler> = {}) =>
  renderOperation({
    routes: { ...routes, ...extra },
    signedIn: true,
    initialEntries: [path],
    extensions: [synopticsExtension],
  });

/** The list's entry of the door device. */
const door = () =>
  within(screen.getByRole('navigation', { name: 'On this plan' }))
    .getByRole('button', { name: /Front door|Door 1/ })
    .closest('li') as HTMLElement;

const item = (view: string, removed = false) => ['p1', 1, view, removed];

describe('plan pages', () => {
  it('SYN-U-151 opens a plan the topic announces, reads it again after a change and closes it on a removal', async () => {
    reads = 0;
    const app = await open('/synoptics/p1');
    const decode = (raw: unknown[]) => ({ id: raw[0], version: raw[1], view: raw[2], removed: raw[3] });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [decode(item('a'))], 1));
    expect(await screen.findByRole('heading', { name: 'Ground floor 1' })).toBeDefined();
    const list = screen.getByRole('navigation', { name: 'On this plan' });
    expect(within(list).getByRole('button', { name: 'Front door' })).toBeDefined();
    expect(within(door()).getByLabelText(/unknown/i)).toBeDefined();

    // A button that commands a device is not the device: no state. The device and the zone have one each.
    expect(within(list).getAllByRole('status')).toHaveLength(2);
    expect(within(within(list).getByText('Unlock').closest('li') as HTMLElement).queryByRole('status')).toBeNull();

    act(() => app.live.emitDelta('synoptics', decode(item('b')), 2));
    expect(await screen.findByRole('heading', { name: 'Ground floor 2' })).toBeDefined();

    act(() => app.live.emitDelta('synoptics', decode(item('b', true)), 3));
    expect(await screen.findByText('This plan is not available')).toBeDefined();
    expect(screen.queryByText(/Ground floor/)).toBeNull();
  });

  it('SYN-U-152 shows nothing of the plan between a resync and the new reading', async () => {
    reads = 0;
    const app = await open('/synoptics/p1');
    const snapshot = { id: 'p1', version: 1, view: 'a', removed: false };
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [snapshot], 1));
    await screen.findByRole('heading', { name: 'Ground floor 1' });

    act(() => app.live.emitResync('synoptics', 'rightsChanged'));
    expect(screen.queryByText(/Ground floor|Front door/)).toBeNull();
    expect(screen.getByText('Loading the plan…')).toBeDefined();

    act(() => app.live.emitSnapshot('synoptics', [snapshot], 2));
    expect(await screen.findByRole('heading', { name: 'Ground floor 2' })).toBeDefined();
  });

  it('SYN-U-153 lists the plans the server gives and reads the list again when the topic speaks', async () => {
    let rows = [{ id: 'p1', name: { en: 'Ground floor' } }];
    const app = await open('/synoptics', { 'GET /api/v1/synoptics': () => ({ items: rows, nextCursor: null }) });
    expect(await screen.findByRole('link', { name: 'Ground floor' })).toBeDefined();

    rows = [];
    act(() => app.live.emitResync('synoptics', 'rightsChanged'));
    expect(await screen.findByText('No plan to show')).toBeDefined();
  });

  it('SYN-U-162 follows the devices in view and shows their states, none while the connection is down', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('navigation', { name: 'On this plan' });
    await waitFor(() => expect(app.live.subscriptions.get('devices')?.filter).toEqual({ ids: ['d1'] }));

    const state = {
      id: 'd1',
      displayName: 'Door 1',
      typeId: 'ac.door',
      overall: 'alarm',
      serverUnavailable: false,
      health: { connectivity: 'online' },
      properties: {},
    };
    act(() => app.live.emitSnapshot('devices', [state], 1));
    expect(await within(door()).findByLabelText(/alarm/i)).toBeDefined();

    act(() => app.liveStatus.set('disconnected'));
    await waitFor(() => expect(within(door()).queryByLabelText(/alarm/i)).toBeNull());
    expect(within(door()).getByLabelText(/unknown/i)).toBeDefined();
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });

  it('SYN-U-036 asks for the devices that come into view and lets the others go, where there are too many for all', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const devicesOf = (side: string) => Array.from({ length: 1500 }, (_, i) => `${side}-${String(i)}`);
    const hall = (id: string, left: number) => ({
      id,
      type: 'zone',
      layer: 'l',
      devices: devicesOf(id),
      label: { en: id },
      points: [
        [left, 0],
        [left + 20, 0],
        [left + 20, 20],
      ],
    });
    const wide = {
      ...document('Two halls'),
      canvas: { width: 2000, height: 100 },
      elements: [hall('west', 0), hall('east', 1980)],
    };
    const app = await open('/synoptics/p1', { 'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: wide }) });
    /** How many devices of each hall are followed. */
    const followed = () => {
      const ids = new Set(
        app.live.open.filter((s) => s.topic === 'devices').flatMap((s) => (s.filter as { ids: string[] }).ids),
      );
      return ['west', 'east'].map((side) => devicesOf(side).filter((id) => ids.has(id)).length);
    };
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('navigation', { name: 'On this plan' });
    const stage = () => Konva.stages.at(-1);
    await waitFor(() => expect(stage()?.scaleX()).toBeGreaterThan(0));
    expect(followed()).toEqual([0, 0]);

    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      // A fifth of the plan is in view: first its one end, then the other.
      const zoomIn = screen.getByRole('button', { name: 'Zoom in' });
      for (let i = 0; i < 7; i++) {
        fireEvent.click(zoomIn);
      }
      const drawing = screen.getByRole('application');
      const move = (key: string, times: number) => {
        for (let i = 0; i < times; i++) {
          fireEvent.keyDown(drawing, { key });
        }
      };
      move('ArrowLeft', 25);
      act(() => void vi.advanceTimersByTime(199));
      expect(followed()).toEqual([0, 0]);
      act(() => void vi.advanceTimersByTime(1));
      expect(followed()).toEqual([1500, 0]);

      move('ArrowRight', 50);
      act(() => void vi.advanceTimersByTime(200));
      expect(followed()).toEqual([1500, 1500]);
      act(() => void vi.advanceTimersByTime(5_200));
      expect(followed()).toEqual([0, 1500]);
    } finally {
      vi.useRealTimers();
    }
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });

  it('SYN-U-038 asks for the counts of its zones and shows them, none while the connection is down', async () => {
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const list = await screen.findByRole('navigation', { name: 'On this plan' });
    const zone = () => within(within(list).getByText(/Hall/).closest('li') as HTMLElement);
    await waitFor(() =>
      expect(app.live.subscriptions.get('aggregates')?.filter).toEqual({
        scopes: [{ kind: 'location', id: 'loc-1' }],
      }),
    );
    expect(zone().getByLabelText(/unknown/i)).toBeDefined();

    const counts = { kind: 'location', scopeId: 'loc-1', total: 9, byState: { alarm: 2, normal: 7 } };
    act(() => app.live.emitSnapshot('aggregates', [counts], 1));
    expect(await zone().findByLabelText(/alarm/i)).toBeDefined();
    act(() => app.live.emitDelta('aggregates', { ...counts, byState: { normal: 9 } }, 2));
    await waitFor(() => expect(zone().queryByLabelText(/alarm/i)).toBeNull());
    expect(zone().queryByLabelText(/unknown/i)).toBeNull();

    act(() => app.liveStatus.set('disconnected'));
    expect(await zone().findByLabelText(/unknown/i)).toBeDefined();
    app.unmount();
  });

  it('SYN-U-165 says in the list that a value is not current and the state of a zone, not by colour alone', async () => {
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const list = await screen.findByRole('navigation', { name: 'On this plan' });
    expect(
      within(list)
        .getByText(/Temperature/)
        .closest('li')?.textContent,
    ).toContain('no current value');
    expect(
      within(within(list).getByText(/Hall/).closest('li') as HTMLElement).getByLabelText(/unknown/i),
    ).toBeDefined();
    app.unmount();
  });

  it('SYN-U-157 reads every page of the list', async () => {
    const app = await open('/synoptics', {
      'GET /api/v1/synoptics': ({ url }) =>
        url.searchParams.get('cursor') === 'next'
          ? { items: [{ id: 'p2', name: { en: 'Roof' } }], nextCursor: null }
          : { items: [{ id: 'p1', name: { en: 'Ground floor' } }], nextCursor: 'next' },
    });
    expect(await screen.findByRole('link', { name: 'Roof' })).toBeDefined();
    expect(screen.getByRole('link', { name: 'Ground floor' })).toBeDefined();
    app.unmount();
  });

  it('SYN-U-161 keeps zoom and position when the plan is read again, and follows the theme', async () => {
    reads = 0;
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const app = await open('/synoptics/p1');
    const snapshot = { id: 'p1', version: 1, view: 'a', removed: false };
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [snapshot], 1));
    await screen.findByRole('heading', { name: 'Ground floor 1' });
    const stage = () => Konva.stages.at(-1);
    await waitFor(() => expect(stage()?.scaleX()).toBe(6));
    fireEvent.click(screen.getByRole('button', { name: 'Zoom in' }));
    const seen = [stage()?.scaleX(), stage()?.x(), stage()?.y()];

    act(() => app.live.emitDelta('synoptics', { ...snapshot, view: 'b' }, 2));
    await screen.findByRole('heading', { name: 'Ground floor 2' });
    await waitFor(() => expect([stage()?.scaleX(), stage()?.x(), stage()?.y()]).toEqual(seen));

    const fill = () => stage()?.findOne('Rect')?.getAttr('stroke') as string | undefined;
    // The theme changes (the test browser does not inherit custom properties, so the answer is given here).
    const computed = vi.spyOn(window, 'getComputedStyle').mockReturnValue({
      getPropertyValue: () => '#123456',
      direction: 'ltr',
    } as unknown as CSSStyleDeclaration);
    window.document.documentElement.setAttribute('data-theme', 'light');
    await waitFor(() => expect(fill()).toBe('#123456'));
    computed.mockRestore();
    window.document.documentElement.removeAttribute('data-theme');
    width.mockRestore();
    height.mockRestore();
  });

  it.each([
    ['ar', 'rtl'],
    ['en', 'ltr'],
  ] as const)(
    'SYN-U-249 the texts of a plan are written in the direction of the language (%s)',
    async (culture, to) => {
      const app = await renderOperation({
        routes,
        signedIn: true,
        culture,
        initialEntries: ['/synoptics/p1'],
        extensions: [synopticsExtension],
      });
      await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
      act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
      await waitFor(() => expect(Konva.stages.at(-1)?.find('Text').length).toBeGreaterThan(0));
      const texts = Konva.stages.at(-1)?.find('Text') ?? [];
      expect(new Set(texts.map((text) => text.getAttr('direction') as string))).toEqual(new Set([to]));
      // The plan itself is not mirrored.
      expect(screen.getByRole('application').getAttribute('dir')).toBe('ltr');
      app.unmount();
    },
  );

  it('SYN-U-156 offers the plans in the navigator, as a screen and not as a journal', async () => {
    const app = await open('/explore', {
      'GET /api/v1/me/permissions': () => ({ permissions: ['operate.devices.view'] }),
    });
    const navigator = await screen.findByRole('navigation', { name: 'Navigator' });
    expect(await within(navigator).findByRole('button', { name: 'Synoptics' })).toBeDefined();
    expect(within(navigator).queryByRole('group', { name: 'Journals' })).toBeNull();
    app.unmount();
  });

  it('SYN-U-155 closes a plan the server does not give', async () => {
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => problem(404, 'synoptics.document.not_found'),
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    expect(await screen.findByText('This plan is not available')).toBeDefined();
  });
});

describe('sparklines', () => {
  it('SYN-U-039 asks once for the sparklines on the screen and appends live values without asking again', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const asked: unknown[] = [];
    const line = (id: string, x: number) => ({
      id,
      layer: 'l1',
      type: 'sparkline',
      device: 'd1',
      property: 'measurement.value',
      x,
      y: 10,
    });
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: {
          ...document('Trends'),
          elements: [line('s1', 10), line('s2', 200), line('far', 90_000)],
        },
      }),
      'POST /api/v1/history/series': async ({ request }) => {
        asked.push(await request.json());
        return { series: [{ device: 'd1', property: 'measurement.value', points: [] }] };
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await waitFor(() => expect(asked).toHaveLength(1));
    expect(asked[0]).toMatchObject({ items: [{ device: 'd1', property: 'measurement.value' }], bucket: 864 });

    await waitFor(() => expect(app.live.subscriptions.has('devices')).toBe(true));
    const state = {
      id: 'd1',
      displayName: 'Probe',
      typeId: 'generic.analog-input',
      overall: 'normal',
      serverUnavailable: false,
      health: { connectivity: 'online' },
      properties: { 'measurement.value': { value: { k: 'dec', v: '21.5' }, quality: 'good' } },
    };
    act(() => app.live.emitSnapshot('devices', [state], 1));
    expect(asked).toHaveLength(1);

    // What was missed while the connection was down is in the history: asked for again.
    act(() => app.liveStatus.set('disconnected'));
    act(() => app.liveStatus.set('connected'));
    await waitFor(() => expect(asked).toHaveLength(2));
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });
});

describe('clicks on a plan', () => {
  const plan = {
    ...document('Ground floor'),
    elements: [
      {
        id: 'z',
        layer: 'l1',
        type: 'zone',
        location: 'loc1',
        label: { en: 'Lobby' },
        points: [
          [0, 0],
          [10, 0],
          [10, 10],
        ],
      },
      {
        id: 'c',
        layer: 'l1',
        type: 'commandButton',
        device: 'd1',
        command: 'lockable.unlock',
        label: { en: 'Unlock' },
        x: 50,
        y: 50,
      },
    ],
  };

  it('SYN-U-042 goes from a zone to the plan of its place, and says when there is none', async () => {
    // One plan, or 404: the server looks at the places above as well.
    const there: { id?: string } = {};
    const read: string[] = [];
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': ({ request }) => {
        read.push(new URL(request.url).pathname);
        return { version: 1, document: plan };
      },
      'GET /api/v1/synoptics/for-location/{id}': () =>
        there.id === undefined ? problem(404, 'synoptics.document.not_found') : { ...there, kind: 'plan', name: {} },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Lobby' }));
    expect(await screen.findByText('There is no plan for this place.')).toBeDefined();
    there.id = 'p2';
    fireEvent.click(screen.getByRole('button', { name: 'Lobby' }));
    // The other plan is asked about on the topic, and read once announced.
    await waitFor(() => expect(app.live.subscriptions.get('synoptics')?.filter).toEqual({ ids: ['p2'] }));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p2', version: 1, view: 'a', removed: false }], 1));
    await waitFor(() => expect(read.at(-1)).toBe('/api/v1/synoptics/p2'));
    app.unmount();
  });

  it('SYN-U-355 says that a place has no plan when the nearest one above is the plan that is open', async () => {
    let asked = 0;
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: plan }),
      'GET /api/v1/synoptics/for-location/{id}': () => {
        asked += 1;
        return { id: 'p1', kind: 'plan', name: {} };
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Lobby' }));
    expect(await screen.findByText('There is no plan for this place.')).toBeDefined();
    expect(asked).toBe(1);
    app.unmount();
  });

  it('SYN-U-181 says when the plan of a place could not be read, and drops an answer that a later click overtook', async () => {
    let answer: () => void = () => undefined;
    let calls = 0;
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: plan }),
      'GET /api/v1/synoptics/for-location/{id}': async () => {
        calls += 1;
        if (calls === 1) {
          await new Promise<void>((resolve) => {
            answer = resolve;
          });
          return { id: 'p2' };
        }
        return problem(500, 'internal.error');
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Lobby' }));
    await waitFor(() => expect(calls).toBe(1));
    fireEvent.click(screen.getByRole('button', { name: 'Lobby' }));
    expect(await screen.findByText('The plan of this place could not be read.')).toBeDefined();
    await act(async () => {
      answer();
      await Promise.resolve();
    });
    expect(app.live.subscriptions.get('synoptics')?.filter).toEqual({ ids: ['p1'] });
    app.unmount();
  });

  it('SYN-U-358 asks the question of a command button also before a command that is sent without one elsewhere', async () => {
    const sent: unknown[] = [];
    const button = plan.elements.find((e) => (e as { type: string }).type === 'commandButton');
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: { ...plan, elements: [{ ...button, confirm: { en: 'Is the hall empty?' } }] },
      }),
      'GET /api/v1/devices/{id}/commands': () => [
        {
          command: 'lockable.unlock',
          parameters: { type: 'object', properties: {} },
          effectiveRisk: 'normal',
          requiresReason: false,
          requiresStepUp: false,
          requiresApproval: false,
          batchable: true,
        },
      ],
      'POST /api/v1/commands': async ({ request }) => {
        sent.push(await request.json());
        return { id: 'c1', isGroup: false, state: 'requested', targetCount: 1 };
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Unlock' }));
    const card = await screen.findByRole('dialog', { name: 'Element details' });
    fireEvent.click(await within(card).findByTestId('command-button'));
    expect((await screen.findByTestId('confirm-dialog')).textContent).toContain('Is the hall empty?');
    expect(sent).toEqual([]);
    fireEvent.click(screen.getByTestId('dialog-confirm'));
    await waitFor(() => expect(sent).toHaveLength(1));
    app.unmount();
  });

  it('SYN-U-365 closes the card with Escape after a command that was asked about', async () => {
    const sent: { arguments: unknown }[] = [];
    const button = plan.elements.find((e) => (e as { type: string }).type === 'commandButton');
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: { ...plan, elements: [{ ...button, command: 'doorMode.setMode', arguments: { mode: 'unlocked' } }] },
      }),
      'GET /api/v1/devices/{id}/commands': () => [
        {
          command: 'doorMode.setMode',
          parameters: {
            type: 'object',
            properties: { mode: { type: 'string', enum: ['unlocked', 'lockedDown'] }, until: { type: 'timestamp' } },
            required: ['mode'],
          },
          effectiveRisk: 'sensitive',
          requiresReason: false,
          requiresStepUp: false,
          requiresApproval: false,
          batchable: true,
        },
      ],
      'POST /api/v1/commands': async ({ request }) => {
        sent.push((await request.json()) as (typeof sent)[number]);
        return { id: 'c1', isGroup: false, state: 'requested', targetCount: 1 };
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Unlock' }));
    const card = await screen.findByRole('dialog', { name: 'Element details' });
    const trigger = await within(card).findByTestId('command-button');
    trigger.focus();
    fireEvent.click(trigger);
    fireEvent.click(await within(card).findByTestId('command-parameters-send'));
    fireEvent.click(await screen.findByTestId('dialog-confirm'));
    await waitFor(() => expect(sent).toHaveLength(1));
    // The focus is in the card again, not lost with the form that was there.
    await waitFor(() => expect(card.contains(globalThis.document.activeElement)).toBe(true));
    fireEvent.keyDown(globalThis.document.activeElement ?? globalThis.document.body, { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Element details' })).toBeNull());
    app.unmount();
  });

  it('SYN-U-359 shows what a command button fixes without a field: it is sent whatever would be chosen there', async () => {
    const sent: { arguments: unknown }[] = [];
    const button = plan.elements.find((e) => (e as { type: string }).type === 'commandButton');
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: { ...plan, elements: [{ ...button, command: 'doorMode.setMode', arguments: { mode: 'unlocked' } }] },
      }),
      'GET /api/v1/devices/{id}/commands': () => [
        {
          command: 'doorMode.setMode',
          parameters: {
            type: 'object',
            properties: { mode: { type: 'string', enum: ['unlocked', 'lockedDown'] }, until: { type: 'timestamp' } },
            required: ['mode'],
          },
          effectiveRisk: 'normal',
          requiresReason: false,
          requiresStepUp: false,
          requiresApproval: false,
          batchable: true,
        },
      ],
      'POST /api/v1/commands': async ({ request }) => {
        sent.push((await request.json()) as (typeof sent)[number]);
        return { id: 'c1', isGroup: false, state: 'requested', targetCount: 1 };
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Unlock' }));
    const card = await screen.findByRole('dialog', { name: 'Element details' });
    fireEvent.click(await within(card).findByTestId('command-button'));
    const form = within(await within(card).findByTestId('command-parameters'));
    expect(form.queryByRole('combobox')).toBeNull();
    expect(form.getByText('mode: unlocked')).toBeDefined();
    expect(form.getByRole('textbox')).toBeDefined();
    fireEvent.click(form.getByTestId('command-parameters-send'));
    await waitFor(() => expect(sent.map((s) => s.arguments)).toEqual([{ mode: 'unlocked' }]));
    app.unmount();
  });

  it('SYN-U-041 runs a command button through the card, and offers none the caller may not run', async () => {
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: plan }),
      'GET /api/v1/devices/{id}/commands': () => [],
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Unlock' }));
    const card = await screen.findByRole('dialog', { name: 'Element details' });
    expect(await within(card).findByText('You may not run this command here.')).toBeDefined();
    expect(within(card).queryByTestId('command-button')).toBeNull();
    fireEvent.keyDown(card, { key: 'Escape' });
    expect(screen.queryByRole('dialog', { name: 'Element details' })).toBeNull();
    app.unmount();
  });

  const automation = (more: object = {}) => ({
    id: 'a1',
    name: { default: 'Night mode', translations: {} },
    enabled: true,
    canRun: true,
    trigger: 'manual',
    mayStart: true,
    needsStepUp: false,
    ...more,
  });
  const openAutomation = async (routes: Record<string, Handler>) => {
    const button = {
      id: 'n',
      type: 'automationButton',
      layer: 'l',
      automation: 'a1',
      text: { en: 'Night' },
      parameters: { level: 2 },
    };
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: { ...document('Desk'), elements: [button] } }),
      ...routes,
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const press = async () => {
      fireEvent.click(await screen.findByRole('button', { name: 'Night' }));
      return within(await screen.findByRole('dialog', { name: 'Element details' }));
    };
    return { app, press };
  };

  it('SYN-U-338 an automation button asks first, and presses that follow each other start one run', async () => {
    const bodies: { parameters: unknown; clientKey: string }[] = [];
    let answer: () => unknown = () => problem(503, 'common.unavailable');
    const { app, press } = await openAutomation({
      'GET /api/v1/automations': () => [automation()],
      'POST /api/v1/automations/{id}/start': async ({ request }) => {
        bodies.push((await request.json()) as (typeof bodies)[number]);
        return answer() as object;
      },
      'GET /api/v1/automation-runs/{id}': () => ({ run: { status: 'running', error: null } }),
    });
    let card = await press();
    expect((await card.findByRole('heading')).textContent?.replaceAll(/[\u2068\u2069]/g, '')).toBe('Start Night mode?');
    expect(bodies).toEqual([]);
    // No answer: asked again it is the same start.
    const start = () => card.getByRole('button', { name: 'Start' });
    fireEvent.click(start());
    fireEvent.click(start());
    expect(await card.findByRole('alert')).toBeDefined();
    answer = () => ({ run: 'run-1' });
    fireEvent.click(start());
    expect(await card.findByText('Started.')).toBeDefined();
    expect(card.queryByRole('button', { name: 'Start' })).toBeNull();
    expect(bodies).toHaveLength(2);
    expect(bodies[0]?.parameters).toEqual({ level: 2 });
    expect(bodies[1]?.clientKey).toBe(bodies[0]?.clientKey);
    // Pressed on the plan once more it is another one, and is asked about again.
    card = await press();
    fireEvent.click(await card.findByRole('button', { name: 'Start' }));
    await waitFor(() => expect(bodies).toHaveLength(3));
    expect(bodies[2]?.clientKey).not.toBe(bodies[0]?.clientKey);
    app.unmount();
  });

  it.each([
    ['skipped', 'aut.start.running', /was running already/],
    ['skipped', 'aut.identity.missing_rights', /may not do this/],
    ['queued', null, /waits for its turn/],
    ['failed', 'aut.step.command_failed', /did not finish/],
    ['succeeded', null, /^Started\.$/],
  ])('SYN-U-340 what became of the start is said: %s, %s', async (status, error, words) => {
    // Its log is written a moment after the answer.
    let reads = 0;
    const { app, press } = await openAutomation({
      'GET /api/v1/automations': () => [automation()],
      'POST /api/v1/automations/{id}/start': () => ({ run: 'run-1' }),
      'GET /api/v1/automation-runs/{id}': () => {
        reads += 1;
        return reads === 1 ? problem(404, 'aut.run.not_found') : { run: { status, error } };
      },
    });
    const card = await press();
    const start = await card.findByRole('button', { name: 'Start' });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      fireEvent.click(start);
      expect(await card.findByText(/Waiting for the answer/)).toBeDefined();
      expect(card.queryByText(/Started/)).toBeNull();
      await waitFor(() => expect(reads).toBe(1));
      await act(() => vi.advanceTimersByTimeAsync(1500));
      expect(await card.findByText(words)).toBeDefined();
      expect(card.queryByText(/[{}]/)).toBeNull();
      const before = reads;
      await act(() => vi.advanceTimersByTimeAsync(20_000));
      // What waits is looked at again; the rest is known.
      expect(reads > before).toBe(status === 'queued');
    } finally {
      vi.useRealTimers();
    }
    app.unmount();
  });

  it.each([
    ['switched off', () => [automation({ enabled: false, mayStart: false })], /switched off/],
    ['gone, or not seen', () => [], /not there/],
    ['started by something else only', () => [automation({ trigger: 'schedule', mayStart: false })], /by hand/],
    ['not fit to run', () => [automation({ canRun: false, mayStart: false })], /cannot run/],
    ['not for this person', () => [automation({ mayStart: false })], /may not start/],
    ['not even to be listed', () => problem(403, 'common.forbidden'), /may not start/],
  ])('SYN-U-339 an automation that is %s cannot be started, and the card says why', async (_, list, why) => {
    const { app, press } = await openAutomation({ 'GET /api/v1/automations': list });
    const card = await press();
    expect(await card.findByText(why)).toBeDefined();
    expect(card.queryByRole('button', { name: 'Start' })).toBeNull();
    app.unmount();
  });

  it('SYN-U-341 an automation that needs a proof starts only with a fresh one, and not when that is cancelled', async () => {
    const bodies: unknown[] = [];
    const { app, press } = await openAutomation({
      'GET /api/v1/automations': () => [automation({ needsStepUp: true })],
      'POST /api/v1/auth/step-up': () => ({ stepUpToken: 'proof', expiresAt: '2026-12-09T10:00:00Z' }),
      'POST /api/v1/automations/{id}/start': async ({ request }) => {
        bodies.push(await request.json());
        return { run: 'run-1' };
      },
      'GET /api/v1/automation-runs/{id}': () => ({ run: { status: 'running', error: null } }),
    });
    const card = await press();
    fireEvent.click(await card.findByRole('button', { name: 'Start' }));
    await screen.findByTestId('step-up-secret');
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByTestId('step-up-secret')).toBeNull());
    expect(bodies).toEqual([]);
    fireEvent.click(await card.findByRole('button', { name: 'Start' }));
    fireEvent.change(await screen.findByTestId('step-up-secret'), { target: { value: 'secret' } });
    fireEvent.click(screen.getByRole('button', { name: 'Verify' }));
    expect(await card.findByText('Started.')).toBeDefined();
    expect(bodies).toEqual([expect.objectContaining({ stepUpToken: 'proof' })]);
    app.unmount();
  });
});

describe('keyboard and search', () => {
  it('SYN-U-044 opens the search of the plan with Ctrl+F on the plan and finds an element by its name', async () => {
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const list = await screen.findByRole('navigation', { name: 'On this plan' });
    expect(screen.queryByRole('search', { name: '' })).toBeNull();
    fireEvent.keyDown(list, { key: 'f', ctrlKey: true });
    const box = screen.getByRole('searchbox', { name: 'Search this plan' });
    fireEvent.change(box, { target: { value: 'nothing like it' } });
    expect(screen.getByText('Nothing found')).toBeDefined();
    fireEvent.keyDown(box, { key: 'Escape' });
    expect(screen.queryByRole('searchbox', { name: 'Search this plan' })).toBeNull();
    app.unmount();
  });

  it('SYN-U-040 gives the menu of a device from its row', async () => {
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('navigation', { name: 'On this plan' });
    fireEvent.contextMenu(within(door()).getByRole('button'));
    const menu = screen.getByRole('menu', { name: 'Actions of the element' });
    fireEvent.keyDown(menu, { key: 'Escape' });
    expect(screen.queryByRole('menu')).toBeNull();
    app.unmount();
  });

  it('SYN-U-385 says when the link of a device could not be copied, also where the browser has no clipboard', async () => {
    Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    const said = vi.spyOn(ProblemToast, 'error');
    const app = await open('/synoptics/p1');
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('navigation', { name: 'On this plan' });
    fireEvent.contextMenu(within(door()).getByRole('button'));
    fireEvent.click(screen.getByRole('menuitem', { name: 'Copy link' }));
    await waitFor(() => expect(said).toHaveBeenCalledWith('The link could not be copied.'));
    expect(screen.queryByRole('menu')).toBeNull();
    app.unmount();
  });
});

describe('show on plan', () => {
  const location = (id: string, parentId: string | null, name: string) => ({
    id,
    parentId,
    name: { default: name, translations: {} },
    kind: 'floor',
  });
  const places = {
    'GET /api/v1/locations': () => ({
      items: [location('site', null, 'Site'), location('floor', 'site', 'First floor')],
      nextCursor: null,
    }),
  };
  const announce = async (app: Awaited<ReturnType<typeof open>>, id: string) => {
    await waitFor(() => expect(app.live.subscriptions.get('synoptics')?.filter).toEqual({ ids: [id] }));
    act(() => app.live.emitSnapshot('synoptics', [{ id, version: 1, view: 'a', removed: false }], 1));
  };

  it('SYN-U-048 goes from "show on plan" to the plan of the deepest place, with the device in its link', async () => {
    const app = await open('/synoptics/show/d1', {
      ...places,
      'GET /api/v1/devices/{id}': () => ({
        id: 'd1',
        type: { id: 'ac.door', version: '1.0.0' },
        displayName: 'Door 1',
        vendorName: 'x',
        locationId: 'floor',
      }),
      'GET /api/v1/synoptics/for-device/{id}': () => ({
        items: [
          { id: 'p-site', location: 'site' },
          { id: 'p1', location: 'floor' },
        ],
        nextCursor: null,
      }),
    });
    await announce(app, 'p1');
    expect(await screen.findByRole('navigation', { name: 'On this plan' })).toBeDefined();
    // The plan took the place of the address that sent there.
    expect((screen.getByRole('button', { name: 'Back' }) as HTMLButtonElement).disabled).toBe(true);
    app.unmount();
  });

  it('SYN-U-045 says why when the device cannot be read, instead of waiting for ever', async () => {
    const app = await open('/synoptics/show/d1', {
      ...places,
      'GET /api/v1/devices/{id}': () => problem(404, 'registry.device.not_found'),
      'GET /api/v1/synoptics/for-device/{id}': () => ({ items: [], nextCursor: null }),
    });
    expect(await screen.findByRole('alert')).toBeDefined();
    expect(screen.queryByText('Loading…')).toBeNull();
    app.unmount();
  });

  it('SYN-U-048 says so when a linked device is not on the plan', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const app = await open('/synoptics/p1?focus=elsewhere');
    await announce(app, 'p1');
    expect(await screen.findByText('The device is not on this plan.')).toBeDefined();
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });

  it('SYN-U-047 shows the places above the plan, each a way to its plan', async () => {
    const asked: string[] = [];
    const app = await open('/synoptics/p1', {
      ...places,
      'GET /api/v1/synoptics/{id}': () => ({ version: 1, document: { ...document('Plan'), location: 'floor' } }),
      'GET /api/v1/synoptics/for-location/{id}': ({ request }) => {
        asked.push(new URL(request.url).pathname);
        return problem(404, 'synoptics.document.not_found');
      },
    });
    await announce(app, 'p1');
    const trail = await screen.findByRole('navigation', { name: 'Places above this plan' });
    expect(within(trail).getByText('First floor').getAttribute('aria-current')).toBe('page');
    fireEvent.click(within(trail).getByRole('button', { name: 'Site' }));
    await waitFor(() => expect(asked).toEqual(['/api/v1/synoptics/for-location/site']));
    app.unmount();
  });
});

describe('following new critical alarms', () => {
  const critical = (id: string, device: string) => alarm({ id, device, band: 'critical', priority: 10 });

  it('SYN-U-046 does nothing while off, follows only an alarm that is new, and only offers to while somebody works', async () => {
    const asked: string[] = [];
    const app = await renderOperation({
      routes: {
        ...routes,
        'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
        'GET /api/v1/synoptics/for-device/{id}': ({ params }) => {
          asked.push(params['id'] ?? '');
          return { items: [], nextCursor: null };
        },
      },
      signedIn: true,
      initialEntries: ['/synoptics/p1'],
      extensions: [synopticsExtension, alarmsExtension],
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const follow = await screen.findByRole('checkbox', { name: 'Follow new critical alarms' });
    act(() => app.live.emitSnapshot('alarms', [critical('old', 'd7')], 1));

    act(() => app.live.emitDelta('alarms', critical('while-off', 'd8'), 2));
    expect(screen.queryByText('New critical alarm')).toBeNull();

    fireEvent.click(follow);
    act(() => app.live.emitDelta('alarms', critical('old', 'd7'), 3));
    expect(asked).toEqual([]);

    // A turn of the wheel is work: the plan stays, and the alarm is offered.
    fireEvent.wheel(window);
    act(() => app.live.emitDelta('alarms', critical('busy', 'd9'), 4));
    const offer = (await screen.findByText('New critical alarm')).closest('[role="status"]') as HTMLElement;
    expect(asked).toEqual([]);
    fireEvent.click(within(offer).getByRole('button', { name: 'Show on plan' }));
    await waitFor(() => expect(asked).toEqual(['d9']));
    app.unmount();
  });

  it('SYN-U-046 goes to a new critical alarm at once when nobody works in the plan', async () => {
    const asked: string[] = [];
    localStorage.clear();
    const app = await renderOperation({
      routes: {
        ...routes,
        'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
        'GET /api/v1/synoptics/for-device/{id}': ({ params }) => {
          asked.push(params['id'] ?? '');
          return { items: [], nextCursor: null };
        },
      },
      signedIn: true,
      initialEntries: ['/synoptics/p1'],
      extensions: [synopticsExtension, alarmsExtension],
      platform: {
        storage: { get: (k: string) => (k.startsWith('synoptics.follow.') ? 'true' : null), set: () => undefined },
      },
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('checkbox', { name: 'Follow new critical alarms' });
    act(() => app.live.emitSnapshot('alarms', [], 1));
    act(() => app.live.emitDelta('alarms', critical('new', 'd6'), 2));
    await waitFor(() => expect(asked).toEqual(['d6']));
    app.unmount();
  });
});

describe('widgets on a plan', () => {
  it('SYN-U-278 gives no way to what is hidden: not in the list, the search, as a widget or by a link', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const visibleWhen = { state: ['alarm'] };
    const clock = (id: string, more: object = {}) => ({ id, layer: 'l', type: 'widget', widget: 'clock', ...more });
    const app = await open('/synoptics/p1?focus=d1', {
      'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: {
          ...document('Hidden'),
          elements: [
            { id: 'e', type: 'device', layer: 'l', device: 'd1', label: { en: 'Front door' } },
            { id: 'g', type: 'group', layer: 'l', children: ['e', 'c1'], visibleWhen },
            { id: 'open', type: 'text', layer: 'l', text: { en: 'Always here' } },
            clock('c1'),
            clock('c2', { visibleWhen }),
            clock('c3'),
          ],
        },
      }),
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const list = await screen.findByRole('navigation', { name: 'On this plan' });
    expect(await within(list).findByText('Always here')).toBeDefined();
    expect(within(list).queryByText('Front door')).toBeNull();
    // One of the three clocks: neither the one in the group nor the one its own rule hides.
    expect(await screen.findAllByRole('region', { name: 'Clock' })).toHaveLength(1);
    expect(await screen.findByText('The device is not on this plan.')).toBeDefined();
    fireEvent.keyDown(list, { key: 'f', ctrlKey: true });
    fireEvent.change(screen.getByRole('searchbox', { name: 'Search this plan' }), { target: { value: 'front' } });
    expect(screen.getByText('Nothing found')).toBeDefined();
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });

  it('SYN-U-287 shows a widget only in the zoom range of its layer, of itself and of the group around it', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const clock = (name: string, more: object = {}) => ({
      id: name,
      layer: 'l',
      type: 'widget',
      widget: 'clock',
      label: { en: name },
      ...more,
    });
    const app = await open('/synoptics/p1', {
      'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: {
          ...document('Ranges'),
          layers: [
            { id: 'l', name: {} },
            { id: 'far', name: {}, maxZoom: 7 },
          ],
          elements: [
            clock('Always'),
            clock('Own', { maxZoom: 7 }),
            clock('Near', { minZoom: 7 }),
            clock('Layer', { layer: 'far' }),
            clock('Grouped'),
            { id: 'g', type: 'group', layer: 'l', children: ['Grouped'], maxZoom: 7 },
          ],
        },
      }),
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    const names = ['Always', 'Own', 'Near', 'Layer', 'Grouped'];
    const shown = () => names.filter((name) => screen.queryByRole('region', { name }) !== null);
    // The plan of 100 by 100 fills 600 pixels: six times.
    await waitFor(() => expect(shown()).toEqual(['Always', 'Own', 'Layer', 'Grouped']));
    fireEvent.click(screen.getByRole('button', { name: 'Zoom in' }));
    expect(shown()).toEqual(['Always', 'Near']);
    fireEvent.click(screen.getByRole('button', { name: 'Zoom out' }));
    expect(shown()).toEqual(['Always', 'Own', 'Layer', 'Grouped']);
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });

  it('SYN-U-049 draws clock, counters and a video tile as text over the plan', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const widget = (id: string, kind: string, extra: object = {}) => ({
      id,
      layer: 'l',
      type: 'widget',
      widget: kind,
      ...extra,
    });
    const app = await open('/synoptics/p1', {
      'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: {
          ...document('Widgets'),
          elements: [
            widget('c', 'clock'),
            widget('n', 'stateCounters', { location: 'loc-1' }),
            widget('v', 'videoTile'),
          ],
        },
      }),
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    expect(await screen.findByRole('region', { name: 'Clock' })).toBeDefined();
    expect(screen.getByRole('region', { name: 'State counters' })).toBeDefined();
    expect(
      within(screen.getByRole('region', { name: 'Video' })).getByText('Video is not available yet.'),
    ).toBeDefined();
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });
});

describe('list widgets on a plan', () => {
  it('SYN-U-049 lists the alarms of a place as the server says them, and follows the events of the place', async () => {
    const width = vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(800);
    const height = vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(600);
    const widget = (id: string, kind: string) => ({
      id,
      layer: 'l',
      type: 'widget',
      widget: kind,
      filter: { locations: ['loc-1'] },
    });
    const app = await renderOperation({
      routes: {
        ...routes,
        'GET /api/v1/site': () => ({ id: 's', name: { default: 'Main' }, defaultTimezone: 'UTC', version: 1 }),
        'GET /api/v1/alarms': ({ request }) =>
          new URL(request.url).searchParams.get('location') === 'loc-1' ? [{ id: 'in' }] : [],
        'GET /api/v1/synoptics/{id}': () => ({
          version: 1,
          document: { ...document('Lists'), elements: [widget('a', 'alarmList'), widget('e', 'eventList')] },
        }),
      },
      signedIn: true,
      initialEntries: ['/synoptics/p1'],
      extensions: [synopticsExtension, alarmsExtension],
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    await screen.findByRole('region', { name: 'Alarms' });
    act(() =>
      app.live.emitSnapshot(
        'alarms',
        [
          alarm({ id: 'in', ruleKey: 'rule.inside', titleKey: '' }),
          alarm({ id: 'out', ruleKey: 'rule.outside', titleKey: '' }),
        ],
        1,
      ),
    );
    const list = screen.getByRole('region', { name: 'Alarms' });
    expect(await within(list).findByText('rule.inside')).toBeDefined();
    expect(within(list).queryByText('rule.outside')).toBeNull();
    // The band in words and whether it was acknowledged; the row opens the alarm.
    const row = within(list).getByRole('button', { name: /High.*rule\.inside/ });
    expect(row.textContent).toMatch(/Active/);
    act(() => app.liveStatus.set('disconnected'));
    expect(await within(list).findByTestId('stale-note')).toBeDefined();
    await waitFor(() => expect(app.live.subscriptions.get('events')?.filter).toEqual({ locationsSubtree: ['loc-1'] }));
    width.mockRestore();
    height.mockRestore();
    app.unmount();
  });
});

describe('the rest of a plan', () => {
  it('SYN-U-041 asks which devices a group button stands for and says how many', async () => {
    const asked: string[] = [];
    const app = await open('/synoptics/p1', {
      'GET /api/v1/synoptics/{id}': () => ({
        version: 1,
        document: {
          ...document('Group'),
          elements: [
            {
              id: 'g',
              layer: 'l',
              type: 'commandButton',
              command: 'lockable.lock',
              group: { types: ['ac.door'], location: 'loc-1' },
              label: { en: 'Lock all' },
            },
          ],
        },
      }),
      'GET /api/v1/devices': ({ request }) => {
        asked.push(new URL(request.url).search);
        return {
          items: [
            { id: 'd1', displayName: 'Door 1' },
            { id: 'd2', displayName: 'Door 2' },
          ],
          nextCursor: null,
        };
      },
      'GET /api/v1/devices/{id}/commands': () => [],
    });
    await waitFor(() => expect(app.live.subscriptions.has('synoptics')).toBe(true));
    act(() => app.live.emitSnapshot('synoptics', [{ id: 'p1', version: 1, view: 'a', removed: false }], 1));
    fireEvent.click(await screen.findByRole('button', { name: 'Lock all' }));
    const card = await screen.findByRole('dialog', { name: 'Element details' });
    expect(await within(card).findByTestId('bulk-commands')).toBeDefined();
    expect(within(card).getByTestId('bulk-commands').getAttribute('aria-label')).toMatch(/2/);
    expect(asked.some((q) => q.includes('type=ac.door') && q.includes('location=loc-1'))).toBe(true);
    app.unmount();
  });
});
