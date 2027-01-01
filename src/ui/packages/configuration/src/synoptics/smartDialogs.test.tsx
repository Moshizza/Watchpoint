import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem, type Handler } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { device, filterDevices } from '../test-support/registry.tsx';

const of = (id: string, name: string, type: string, more: object = {}) =>
  device(id, name, { type: { id: type, version: '1.0.0' }, ...more });
const site = [
  of('door', 'Door 1', 'acme.door'),
  of('door2', 'Door 2', 'acme.door'),
  of('reader', 'Reader 1', 'acme.reader', { parentId: 'door' }),
  of('reader2', 'Reader 2', 'acme.reader'),
  of('cam', 'Camera 1', 'acme.camera'),
  of('cam2', 'Camera 2', 'acme.camera'),
];
const link = (from: string, to: string) => ({ id: `${from}-${to}`, kind: 'cameraViews', from, to, version: 1 });

const block = {
  id: 'block',
  name: { en: 'Door block' },
  parameters: [
    { name: 'door', kind: 'device', types: ['acme.door'] },
    { name: 'reader', kind: 'device', types: ['acme.reader'] },
    { name: 'camera', kind: 'device', types: ['acme.camera'] },
    { name: 'note', kind: 'text' },
  ],
  elements: [
    { type: 'device', device: '$door', x: 0, y: 0 },
    { type: 'device', device: '$reader', x: 40, y: 0 },
    { type: 'device', device: '$camera', x: 80, y: 0 },
    { type: 'text', text: '$note', x: 0, y: 30 },
  ],
};
const door = [
  { type: 'shape', shape: 'rect', x: 100, y: 100, w: 80, h: 40 },
  { type: 'device', device: 'door', x: 120, y: 120, showLabel: false },
  { type: 'text', text: { en: 'Main door' }, x: 100, y: 145 },
];

const open = async (
  elements: object[],
  options: {
    links?: object[];
    own?: object[];
    library?: object[];
    changesSite?: boolean;
    routes?: Record<string, Handler>;
  } = {},
) => {
  const plan = { ...planContent('p1', elements), ...(options.own === undefined ? {} : { smartSymbols: options.own }) };
  const server = planServer({ p1: plan });
  server.library = {
    changesSmart: options.changesSite ?? true,
    types: [],
    site: [],
    smart: (options.library ?? []).map((one) => {
      const { id, name } = one as { id: string; name: { en: string } };
      return { id, name: name.en, plans: 3 };
    }),
  };
  server.symbols = Object.fromEntries((options.library ?? []).map((one) => [(one as { id: string }).id, one]));
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices': ({ url }) => ({ items: filterDevices(site, url), nextCursor: null }),
      'GET /api/v1/devices/{id}': ({ params }) =>
        site.find((one) => one.id === params['id']) ?? problem(404, 'registry.device.not_found'),
      'GET /api/v1/devices/{id}/children': ({ params }) => ({
        items: site.filter((one) => one.parentId === params['id']),
        nextCursor: null,
      }),
      'GET /api/v1/devices/{id}/links': ({ params }) => ({
        items: params['id'] === 'door' ? (options.links ?? [link('cam', 'door')]) : [],
        nextCursor: null,
      }),
      'GET /api/v1/types/{id}/versions/{version}': () => cameraType,
      ...options.routes,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    server,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return server.writes.findLast((w) => w.id === 'p1')?.content as {
        elements: Record<string, unknown>[];
        smartSymbols?: Record<string, unknown>[];
      };
    },
  };
};
/** What is written, without the marks around a value that keep its direction. */
const said = (text: string) => (shown: string) => shown.replace(/[\u2066-\u2069]/g, '') === text;
const dialog = () => within(screen.getByRole('dialog'));
const press = (name: string) => fireEvent.click(dialog().getByRole('button', { name }));
const tab = (name: string) => fireEvent.click(screen.getByRole('tab', { name }));
const select = async (...ids: string[]) => {
  const list = await screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = ids.includes(option.value);
  });
  fireEvent.change(list);
};
const write = (name: string, value: string) =>
  fireEvent.change(dialog().getByRole('textbox', { name: said(name) }), { target: { value } });
const slot = (name: string) => within(document.querySelector(`[data-slot="${name}"]`) as HTMLElement);
const ready = (name: string) => !dialog().getByRole<HTMLButtonElement>('button', { name }).disabled;

describe('the dialogs of smart symbols', () => {
  it('SYN-U-091 makes one of the selection: what it cannot hold is said, its slots are named, one step', async () => {
    const { app, saved } = await open(door);
    await select('e0', 'e1', 'e2');
    fireEvent.click(screen.getByRole('button', { name: 'Make a smart symbol…' }));
    await dialog().findByRole('textbox', { name: said('Slot for Door 1') });
    expect(dialog().getByRole('region', { name: 'This is lost in the symbol' }).textContent).toContain(
      'Device: Show the name',
    );
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    // Without a name it is not made, nor with one that is none.
    expect(ready('Make')).toBe(false);
    write('Name in English', 'Door block');
    expect(ready('Make')).toBe(true);
    fireEvent.click(dialog().getByRole('checkbox', { name: said('Ask for this text: Main door') }));
    write('Slot for Main door', 'the note');
    expect(ready('Make')).toBe(false);
    write('Slot for Main door', 'DOOR');
    expect(dialog().getAllByText('Two slots have this name.')).toHaveLength(2);
    write('Slot for Main door', 'note');
    press('Make');
    const { elements, smartSymbols } = await saved();
    expect(elements).toHaveLength(1);
    expect(elements[0]).toMatchObject({
      type: 'smartSymbolInstance',
      definition: smartSymbols?.[0]?.['id'],
      parameters: { door: 'door', note: { en: 'Main door' } },
    });
    expect(smartSymbols?.[0]).toMatchObject({
      name: { en: 'Door block' },
      parameters: [
        { name: 'door', kind: 'device', types: ['acme.door'] },
        { name: 'note', kind: 'text' },
      ],
    });
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    const back = await saved();
    expect(back.elements).toHaveLength(3);
    expect(back.smartSymbols).toBeUndefined();
    app.unmount();
  });

  it('SYN-U-092 made again in place of another it says what changes with it, and keeps the names of its slots', async () => {
    const before = {
      ...block,
      parameters: [{ name: 'entrance', kind: 'device', types: ['acme.door'] }, block.parameters[3]],
    };
    const instance = {
      type: 'smartSymbolInstance',
      definition: 'block',
      parameters: { entrance: 'door2', note: { en: 'x' } },
    };
    const { app, saved } = await open([...door, instance], { own: [before] });
    await select('e0', 'e1', 'e2');
    fireEvent.click(screen.getByRole('button', { name: 'Make a smart symbol…' }));
    fireEvent.change(await dialog().findByRole('combobox', { name: 'In place of' }), { target: { value: 'block' } });
    expect(dialog().getByText(said('1 place on this plan changes with it.'))).toBeDefined();
    await waitFor(() =>
      expect(dialog().getByRole<HTMLInputElement>('textbox', { name: said('Slot for Door 1') }).value).toBe('entrance'),
    );
    expect(dialog().getByRole<HTMLInputElement>('textbox', { name: said('Slot for Main door') }).value).toBe('note');
    expect(dialog().getByRole<HTMLInputElement>('textbox', { name: 'Name in English' }).value).toBe('Door block');
    press('Make again');
    const { elements, smartSymbols } = await saved();
    expect(smartSymbols).toHaveLength(1);
    expect((smartSymbols?.[0]?.['elements'] as object[]).length).toBe(3);
    expect(elements.map((e) => [e['definition'], (e['parameters'] as Record<string, unknown>)['entrance']])).toEqual([
      ['block', 'door'],
      ['block', 'door2'],
    ]);
    app.unmount();
  });

  it('SYN-U-092 of two readers it says to look which is which, and not of the door', async () => {
    const before = {
      ...block,
      parameters: [
        { name: 'door', kind: 'device', types: ['acme.door'] },
        { name: 'inside', kind: 'device', types: ['acme.reader'] },
        { name: 'outside', kind: 'device', types: ['acme.reader'] },
      ],
      elements: [],
    };
    const devices = ['reader2', 'door', 'reader'].map((one) => ({ type: 'device', device: one, x: 0, y: 0 }));
    const { app } = await open(devices, { own: [before] });
    await select('e0', 'e1', 'e2');
    fireEvent.click(screen.getByRole('button', { name: 'Make a smart symbol…' }));
    const look = /look whether this is the same one as before/;
    await dialog().findByRole('textbox', { name: said('Slot for Reader 2') });
    expect(dialog().queryByText(look)).toBeNull();
    fireEvent.change(dialog().getByRole('combobox', { name: 'In place of' }), { target: { value: 'block' } });
    const field = (name: string) => dialog().getByRole<HTMLInputElement>('textbox', { name: said(`Slot for ${name}`) });
    await waitFor(() => expect(field('Reader 2').value).toBe('inside'));
    expect([field('Door 1').value, field('Reader 1').value]).toEqual(['door', 'outside']);
    const marked = (name: string) =>
      within(field(name).closest('[data-testid=candidate]') as HTMLElement).queryByText(look) !== null;
    expect(['Reader 2', 'Door 1', 'Reader 1'].map(marked)).toEqual([true, false, true]);
    app.unmount();
  });

  it('SYN-U-093 a device put as a smart symbol brings what is linked to it, marked, and what is left is asked', async () => {
    const { app, saved } = await open([], { own: [block] });
    tab('Devices');
    fireEvent.change(await screen.findByRole('combobox', { name: 'Put a device as' }), { target: { value: 'block' } });
    const put = screen.getByRole<HTMLButtonElement>('button', { name: 'Put…' });
    expect(put.disabled).toBe(true);
    fireEvent.click(await screen.findByRole('checkbox', { name: 'Door 1' }));
    fireEvent.click(put);
    await slot('reader').findByText('Reader 1');
    expect(await slot('camera').findByText('Camera 1')).toBeDefined();
    const mark = /^Filled by itself/;
    expect(slot('reader').getByText(mark)).toBeDefined();
    expect(slot('camera').getByText(mark)).toBeDefined();
    // The person chose this one.
    expect(slot('door').queryByText(mark)).toBeNull();
    expect(dialog().getByText(said('Still missing: note.'))).toBeDefined();
    expect(ready('Add')).toBe(false);
    fireEvent.change(slot('note').getByRole('textbox', { name: 'Text in English' }), { target: { value: 'North' } });
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    press('Add');
    const { elements } = await saved();
    expect(elements).toEqual([
      expect.objectContaining({
        type: 'smartSymbolInstance',
        definition: 'block',
        parameters: { door: 'door', reader: 'reader', camera: 'cam', note: { en: 'North' } },
      }),
    ]);
    // What is in it is on the plan.
    expect(screen.getAllByText('On the plan')).toHaveLength(3);
    app.unmount();
  });

  it('SYN-U-094 of two that fit none is taken, and what a person took out stays out', async () => {
    const { app } = await open([], { own: [block], links: [link('cam', 'door'), link('cam2', 'door')] });
    tab('Smart symbols');
    fireEvent.click(await screen.findByRole('button', { name: said('Put Door block') }));
    expect(dialog().getByText(said('Still missing: door, reader, camera, note.'))).toBeDefined();
    fireEvent.change(slot('door').getByRole('textbox'), { target: { value: 'Door' } });
    fireEvent.click(await slot('door').findByRole('button', { name: /Door 1/ }));
    await slot('reader').findByText('Reader 1');
    expect(dialog().getByText(said('Still missing: camera, note.'))).toBeDefined();
    fireEvent.click(slot('reader').getByRole('button', { name: /Reader 1/ }));
    expect(dialog().getByText(said('Still missing: reader, camera, note.'))).toBeDefined();
    app.unmount();
  });

  it('SYN-U-094 an instance says what it lacks, is changed, and is taken apart in one step', async () => {
    const instance = {
      type: 'smartSymbolInstance',
      definition: 'block',
      x: 200,
      y: 200,
      label: { en: 'Entrance' },
      parameters: { door: 'door', reader: 'reader', camera: 'cam' },
    };
    const { app, saved } = await open([instance], { library: [block] });
    await select('e0');
    expect(await screen.findByText(said('Still missing: note.'))).toBeDefined();
    fireEvent.click(within(screen.getByTestId('properties')).getByRole('button', { name: 'Change…' }));
    fireEvent.change(slot('note').getByRole('textbox', { name: 'Text in English' }), { target: { value: 'North' } });
    press('Apply');
    expect((await saved()).elements[0]?.['parameters']).toEqual({ ...instance.parameters, note: { en: 'North' } });
    fireEvent.click(screen.getByRole('button', { name: 'Take the smart symbol apart' }));
    expect(screen.getByText(/^The smart symbol had a name/)).toBeDefined();
    const { elements, smartSymbols } = await saved();
    expect(elements.map((e) => [e['type'], e['device'] ?? e['text'], e['x'], e['y']])).toEqual([
      ['device', 'door', 200, 200],
      ['device', 'reader', 240, 200],
      ['device', 'cam', 280, 200],
      ['text', { en: 'North' }, 200, 230],
    ]);
    // A symbol of the site never becomes one of the plan by itself.
    expect(smartSymbols).toBeUndefined();
    expect(elements.some((e) => 'librarySymbols' in e)).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect((await saved()).elements).toHaveLength(1);
    app.unmount();
  });

  it('SYN-U-095 one of the site is written into the draft first, and says how many plans change with it', async () => {
    const { app, server, saved } = await open(door, { library: [block] });
    await select('e0', 'e1', 'e2');
    fireEvent.click(screen.getByRole('button', { name: 'Make a smart symbol…' }));
    fireEvent.click(await dialog().findByRole('radio', { name: 'In the library of the site' }));
    fireEvent.change(dialog().getByRole('combobox', { name: 'In place of' }), { target: { value: 'block' } });
    expect(dialog().getByText(said('3 published plans change with it.'))).toBeDefined();
    await waitFor(() => expect(ready('Make again')).toBe(true));
    server.refuse = problem(403, 'common.auth.forbidden');
    press('Make again');
    await dialog().findByRole('alert');
    // Refused: the plan is as it was, and what was written is still there.
    expect(server.writes).toEqual([]);
    server.refuse = undefined;
    press('Make again');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    const plan = await saved();
    expect(server.writes.map((w) => w.id)).toEqual(['block', 'p1']);
    expect((server.writes[0]?.content as { elements: object[] }).elements).toHaveLength(3);
    expect(plan.smartSymbols).toBeUndefined();
    expect(plan).not.toHaveProperty('librarySymbols');
    expect(plan.elements[0]).toMatchObject({ definition: 'block' });
    app.unmount();
  });

  it('SYN-U-095 the library of the site is changed only by who has the right over the plans of the site', async () => {
    const { app } = await open(door, {
      library: [block],
      own: [{ ...block, id: 'own', name: { en: 'Own block' } }],
      changesSite: false,
    });
    await select('e0', 'e1');
    fireEvent.click(screen.getByRole('button', { name: 'Make a smart symbol…' }));
    await dialog().findByRole('radio', { name: 'In this plan' });
    expect(dialog().queryByRole('radio', { name: 'In the library of the site' })).toBeNull();
    press('Cancel');
    tab('Smart symbols');
    // They may put one of the site, and delete one of the plan.
    expect(await screen.findByRole('button', { name: said('Put Door block') })).toBeDefined();
    expect(screen.queryByRole('button', { name: said('Delete Door block') })).toBeNull();
    expect(screen.getByRole('button', { name: said('Delete Own block') })).toBeDefined();
    app.unmount();
  });

  it('SYN-U-095 one that this plan does not use is deleted: of the site after a question that says who uses it', async () => {
    const own = { ...block, id: 'own', name: { en: 'Own block' } };
    const instance = { type: 'smartSymbolInstance', definition: 'own', parameters: {} };
    const { app, server } = await open([instance], { own: [own], library: [block] });
    tab('Smart symbols');
    const remove = await screen.findByRole<HTMLButtonElement>('button', { name: said('Delete Door block') });
    expect(screen.getByRole<HTMLButtonElement>('button', { name: said('Delete Own block') }).disabled).toBe(true);
    expect((await axe.run(screen.getByRole('tabpanel'))).violations).toEqual([]);
    fireEvent.click(remove);
    const question = within(await screen.findByRole('dialog'));
    expect(question.getByText(/3.? published plans use it/)).toBeDefined();
    fireEvent.click(question.getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(screen.queryByRole('button', { name: said('Delete Door block') })).toBeNull());
    expect(server.writes).toEqual([expect.objectContaining({ id: 'block', operation: 'delete' })]);
    app.unmount();
  });
});
