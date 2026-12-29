import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { TabLink } from '@watchpoint/operation';
import { drawList, looksOf, readPlan } from '@watchpoint/operation/synoptics';
import { problem, type Handler } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import Konva from 'konva';
import { describe, expect, it } from 'vitest';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { atFirst, simulated, usedProperties, valueOf, type Invented, type Known } from './simulation.ts';

const smokeType = { ...cameraType, ref: { id: 'acme.smoke', version: '1' }, category: 'fire' };
const known: Known[] = [
  { id: 'd1', name: 'Door 1', typeId: 'acme.camera', typeVersion: '1' },
  { id: 's1', name: 'Smoke 1', typeId: 'acme.smoke', typeVersion: '1' },
];
const types = new Map([
  ['acme.camera/versions/1', cameraType],
  ['acme.smoke/versions/1', smokeType],
]);
const elements = [
  { type: 'device', device: 'd1', x: 10, y: 10 },
  { type: 'device', device: 's1', x: 60, y: 10 },
  { type: 'device', device: 'hidden', x: 90, y: 10 },
  { type: 'value', device: 'd1', property: 'occupancy.count', x: 10, y: 60, w: 80, h: 20 },
  {
    type: 'shape',
    shape: 'rect',
    device: 'd1',
    x: 10,
    y: 90,
    w: 20,
    h: 20,
    appearance: [{ when: { property: 'doorPosition.position', in: ['open'] }, badge: 'open', blink: true }],
    visibleWhen: { state: ['alarm', 'normal'] },
  },
  {
    type: 'zone',
    location: 'hall',
    points: [
      [0, 0],
      [9, 0],
      [9, 9],
    ],
  },
  {
    type: 'zone',
    devices: ['d1', 's1'],
    points: [
      [0, 0],
      [9, 0],
      [9, 9],
    ],
  },
];
const itemsOf = (all: object[]) => {
  const plan = readPlan(planContent('p1', all));
  return plan === undefined
    ? []
    : drawList(plan, { culture: 'en', words: { deleted: '', unavailable: '', broken: 'broken' } });
};
const looks = (more: Partial<Invented> = {}) =>
  looksOf(
    itemsOf(elements),
    simulated(
      itemsOf(elements),
      known,
      types,
      { ...atFirst, ...more },
      {
        culture: 'en',
        counted: (state, count) => `${String(count)} ${state}`,
      },
    ),
  );
const statesOf = (more?: Partial<Invented>) => ['e0', 'e1', 'e2', 'e5', 'e6'].map((id) => looks(more).get(id)?.state);

const stateOf = (id: string, typeId: string, name: string) => ({
  id,
  displayName: name,
  typeId,
  typeVersion: '1',
  overall: 'fault',
  serverUnavailable: false,
  health: { connectivity: 'online', faults: [] },
  properties: { 'occupancy.count': { value: { k: 'int', v: 7 }, quality: 'good' } },
});
const open = async (
  seen = [stateOf('d1', 'acme.camera', 'Door 1'), stateOf('s1', 'acme.smoke', 'Smoke 1')],
  routes: Record<string, Handler> = {},
) => {
  const server = planServer({ p1: planContent('p1', elements) });
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/types/{id}/versions/{version}': ({ params }) =>
        params['id'] === 'acme.smoke' ? smokeType : cameraType,
      ...routes,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  await waitFor(() => expect(app.live.subscriptions.has('devices')).toBe(true));
  act(() => app.live.emitSnapshot('devices', seen, 1));
  return { app, server };
};
const toggle = () => fireEvent.click(screen.getByRole('button', { name: 'Simulation' }));
const panel = () => within(screen.getByTestId('simulation'));
const select = (...ids: string[]) => {
  const list = screen.getByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = ids.includes(option.value);
  });
  fireEvent.change(list);
};
const written = () => (Konva.stages.at(-1)?.find('Text') ?? []).map((node) => (node as Konva.Text).text());

describe('the simulation of the editor', () => {
  it('SYN-U-099 a scenario gives each device its state; one the person does not see stays unknown', () => {
    expect(statesOf()).toEqual(['normal', 'normal', 'unknown', 'normal', 'normal']);
    expect(statesOf({ scenario: 'alarm' })).toEqual(['alarm', 'alarm', 'unknown', 'alarm', 'alarm']);
    expect(statesOf({ scenario: 'offline' })).toEqual(['offline', 'offline', 'unknown', 'offline', 'offline']);
    // The devices of the fire system, and the zone that has one.
    expect(statesOf({ scenario: 'fire' })).toEqual(['normal', 'alarm', 'unknown', 'normal', 'alarm']);
    // Set by hand goes before the scenario.
    const states = new Map([
      ['d1', 'fault' as const],
      ['hall', 'alarm' as const],
    ]);
    expect(statesOf({ states })).toEqual(['fault', 'normal', 'unknown', 'alarm', 'fault']);
    expect(looks({ states }).get('e5')?.text).toBe('1 alarm');
  });

  it('SYN-U-099 invented values drive readings and rules as real ones do', () => {
    const values = new Map([
      [
        'd1',
        new Map([
          ['occupancy.count', '12'],
          ['doorPosition.position', 'open'],
        ]),
      ],
    ]);
    expect(looks().get('e3')).toMatchObject({ text: '—', noReading: true });
    expect(looks({ values }).get('e3')).toMatchObject({ text: '12', noReading: false });
    expect(looks({ values }).get('e4')).toMatchObject({ badge: 'open', blink: true, visible: true });
    // What cannot be reached has no current reading, and what is hidden for an operator is hidden here.
    expect(looks({ values, scenario: 'offline' }).get('e3')?.noReading).toBe(true);
    expect(looks({ values, scenario: 'offline' }).get('e4')?.visible).toBe(false);
    expect(valueOf('1,5', 'decimal')).toEqual({ k: 'dec', v: '1.5' });
    expect([valueOf('1,5', 'integer'), valueOf('x', 'decimal'), valueOf('', 'boolean')]).toEqual([
      undefined,
      undefined,
      undefined,
    ]);
    // Only what the plan uses, also in an expression.
    const asks = { when: { expression: 'device.lock.locked' }, blink: true };
    const items = itemsOf([...elements, { type: 'device', device: 'd1', appearance: [asks], x: 0, y: 0 }]);
    expect(usedProperties(itemsOf(elements), 'd1', cameraType)).toEqual(['doorPosition.position', 'occupancy.count']);
    expect(usedProperties(items, 'd1', cameraType)).toEqual([
      'lock.locked',
      'doorPosition.position',
      'occupancy.count',
    ]);
    expect(usedProperties(items, 's1', smokeType)).toEqual([]);
  });

  it('SYN-U-100 while it is on the page says so, nothing can be changed or sent, and live states change nothing', async () => {
    const { app, server } = await open();
    expect(screen.queryByText(/^SIMULATION/)).toBeNull();
    await waitFor(() => expect(written()).toContain('7'));
    toggle();
    expect(screen.getByText(/^SIMULATION: these states are invented/)).toBeDefined();
    expect(screen.getByTestId('drawing-frame').dataset['simulating']).toBe('true');
    await waitFor(() => expect(written()).not.toContain('7'));
    expect(await panel().findByRole('radio', { name: /^Fire/ })).toBeDefined();
    expect(panel().getByText(/device of this plan is not known to you/)).toBeDefined();
    select('e0');
    const count = await panel().findByRole('textbox', { name: /count/i });
    fireEvent.change(count, { target: { value: '1.5' } });
    expect(panel().getByText('This is not a whole number.')).toBeDefined();
    fireEvent.change(count, { target: { value: '42' } });
    await waitFor(() => expect(written()).toContain('42'));
    expect((await axe.run(screen.getByTestId('simulation'))).violations).toEqual([]);
    act(() => app.live.emitSnapshot('devices', [stateOf('d1', 'acme.camera', 'Door 1')], 2));
    expect(written()).toContain('42');
    // Neither the buttons nor the keys change the plan.
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Remove' }).disabled).toBe(true);
    fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'Delete' });
    fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'ArrowRight' });
    fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'd', ctrlKey: true });
    expect(screen.getByTestId('save-status').dataset['status']).toBe('saved');
    toggle();
    expect(screen.queryByText(/^SIMULATION/)).toBeNull();
    await waitFor(() => expect(written()).toContain('7'));
    // Switched on again it begins anew.
    toggle();
    await waitFor(() => expect(written()).not.toContain('7'));
    expect(written()).not.toContain('42');
    expect(server.writes).toEqual([]);
    expect(JSON.stringify([...Array(localStorage.length)].map((_, i) => localStorage.key(i)))).not.toContain('simul');
    app.unmount();
  });

  it('SYN-U-100 fire is offered only with a device of it, and a device whose type is not read has its state only', async () => {
    const { app } = await open([stateOf('d1', 'acme.camera', 'Door 1')], {
      'GET /api/v1/types/{id}/versions/{version}': () => problem(404, 'model.type.not_found'),
    });
    toggle();
    select('e0');
    expect(await panel().findByText(/^The type of this device cannot be read/, {}, { timeout: 5000 })).toBeDefined();
    expect(panel().getAllByRole('radio')).toHaveLength(3);
    expect(panel().queryByRole('textbox')).toBeNull();
    fireEvent.change(panel().getByRole('combobox', { name: 'State' }), { target: { value: 'fault' } });
    expect(panel().getByRole<HTMLSelectElement>('combobox', { name: 'State' }).value).toBe('fault');
    // A scenario is about all: what was set before it ends.
    fireEvent.click(panel().getByRole('radio', { name: 'All in alarm' }));
    expect(panel().getByRole<HTMLSelectElement>('combobox', { name: 'State' }).value).toBe('');
    app.unmount();
  });

  it('SYN-U-100 another plan in the same tab ends it', async () => {
    const server = planServer({ p1: planContent('p1', elements), p2: planContent('p2', elements) });
    const links = ['p1', 'p2'].map((id) => <TabLink key={id} to={`/config/synoptics/${id}`}>{`go ${id}`}</TabLink>);
    const app = await renderPlans(server, '/config/synoptics/p1', {
      extensions: [{ id: 'links', topBar: <>{links}</> }],
    });
    await screen.findByTestId('plan-editor');
    toggle();
    expect(screen.getByText(/^SIMULATION/)).toBeDefined();
    // Straight to the other one, without the list between them; and back it does not come on again.
    for (const id of ['p2', 'p1']) {
      const before = screen.getByTestId('plan-editor');
      fireEvent.click(screen.getByRole('link', { name: `go ${id}` }));
      await waitFor(() => expect(screen.getByTestId('plan-editor')).not.toBe(before));
      expect(screen.queryByText(/^SIMULATION/)).toBeNull();
      expect(screen.getByTestId('drawing-frame').dataset['simulating']).toBe('false');
    }
    app.unmount();
  });
});
