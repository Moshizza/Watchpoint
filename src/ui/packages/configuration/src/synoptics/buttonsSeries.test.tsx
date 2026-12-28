import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { device } from '../test-support/registry.tsx';

const type = {
  ...cameraType,
  properties: {
    ...cameraType.properties,
    'measurement.value': { valueType: 'decimal', history: { mode: 'everyChange' } },
    'occupancy.count': { valueType: 'integer', history: { mode: 'none' } },
  },
  commands: {
    'lock.unlock': { parameters: { type: 'object', properties: {} } },
    'lock.setMode': {
      parameters: {
        type: 'object',
        properties: { mode: { type: 'string', enum: ['open', 'closed'] }, seconds: { type: 'integer', default: 5 } },
        required: ['mode'],
      },
    },
  },
};
const n = (text: string) => ({ default: text, translations: {} });
const automations = [
  { id: 'a1', name: n('Night mode'), trigger: 'manual', parameters: [{ name: 'level', type: 'int', required: false }] },
  { id: 'a2', name: n('Every morning'), trigger: 'schedule', parameters: [] },
  { id: 'a3', name: n('Close all'), trigger: 'manual', parameters: [] },
];
const devices = [device('d1', 'Door 1'), device('d2', 'Camera 2')];
const open = async (elements: object[] = []) => {
  const server = planServer({ p1: planContent('p1', elements) });
  const asked: URLSearchParams[] = [];
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices': ({ url }) => {
        asked.push(url.searchParams);
        const camera = url.searchParams.get('capability') === 'video';
        const found = devices.filter((d) => d.displayName.includes(url.searchParams.get('text') ?? ''));
        return { items: found.filter((d) => !camera || d.id === 'd2'), nextCursor: null };
      },
      'GET /api/v1/devices/{id}': ({ params }) =>
        devices.find((d) => d.id === params['id']) ?? problem(404, 'registry.device.not_found'),
      'GET /api/v1/types/{id}/versions/{version}': () => type,
      'GET /api/v1/automations': () => automations,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
    asked,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return (server.writes.at(-1)?.content as { elements: Record<string, unknown>[] }).elements;
    },
  };
};
const dialog = () => within(screen.getByRole('dialog'));
const put = (tool: string) => {
  fireEvent.click(screen.getByRole('button', { name: tool }));
  fireEvent.keyDown(screen.getByTestId('editor-canvas'), { key: 'Enter' });
  return dialog();
};
const change = async (id: string) => {
  const list = await screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === id;
  });
  fireEvent.change(list);
  fireEvent.click(within(screen.getByTestId('properties')).getByRole('button', { name: 'Change…' }));
  return dialog();
};
const choose = async (name: string, label = 'Device') => {
  fireEvent.change(dialog().getByLabelText(label), { target: { value: name } });
  fireEvent.click(await dialog().findByRole('button', { name }));
};
const pick = (label: string | RegExp, value: string) =>
  fireEvent.change(dialog().getByLabelText(label), { target: { value } });
const options = (label: string) =>
  [...dialog().getByLabelText<HTMLSelectElement>(label).options].filter((o) => o.value !== '');
const button = (name = 'Add') => dialog().getByRole('button', { name });

describe('buttons and series on a plan', () => {
  it('SYN-U-349 a command button offers the commands the type of the device has, with what they need', async () => {
    const { app, saved } = await open();
    put('Command button');
    // Who presses it needs the right: whoever draws it is told so.
    expect(dialog().getByText(/whoever presses it/)).toBeDefined();
    await choose('Door 1');
    await waitFor(() => expect(options('Command').map((o) => o.value)).toEqual(['lock.unlock', 'lock.setMode']));
    pick('Command', 'lock.setMode');
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    expect(button()).toHaveProperty('disabled', true);
    // The viewer asks for what has no value here.
    expect(dialog().getByText(/left empty is asked for/)).toBeDefined();
    pick(/^mode/, 'open');
    pick('Text in English', 'Open the door');
    pick('Question before it, in English', 'Is the hall empty?');
    fireEvent.click(button());
    put('Command button');
    await choose('Door 1');
    await waitFor(() => expect(options('Command')).toHaveLength(2));
    pick('Command', 'lock.unlock');
    fireEvent.click(button());
    const [mode, unlock] = await saved();
    expect(mode).toMatchObject({
      type: 'commandButton',
      device: 'd1',
      command: 'lock.setMode',
      arguments: { mode: 'open', seconds: 5 },
      text: { en: 'Open the door' },
      confirm: { en: 'Is the hall empty?' },
    });
    expect(unlock).toMatchObject({ command: 'lock.unlock' });
    expect(Object.keys(unlock ?? {})).not.toEqual(expect.arrayContaining(['arguments']));
    app.unmount();
  });

  it('SYN-U-350 a command button for a group keeps its group until a device is chosen', async () => {
    const group = { types: ['acme.camera'], location: 'loc' };
    const { app, saved } = await open([
      { type: 'commandButton', group, command: 'lock.setMode', arguments: { mode: 'closed' } },
      { type: 'commandButton', group, command: 'lock.unlock', later: 'kept' },
    ]);
    await change('e0');
    expect(dialog().getByText(/for a group of devices/)).toBeDefined();
    pick('Text in English', 'Close them');
    fireEvent.click(button('Apply'));
    await change('e1');
    await choose('Door 1');
    // The command of the group is one the device has as well.
    await waitFor(() => expect(dialog().getByLabelText('Command')).toHaveProperty('value', 'lock.unlock'));
    fireEvent.click(button('Apply'));
    expect(await saved()).toEqual([
      {
        id: 'e0',
        layer: 'l',
        type: 'commandButton',
        group,
        command: 'lock.setMode',
        arguments: { mode: 'closed' },
        text: { en: 'Close them' },
      },
      { id: 'e1', layer: 'l', type: 'commandButton', device: 'd1', command: 'lock.unlock', later: 'kept' },
    ]);
    app.unmount();
  });

  it('SYN-U-351 an automation button offers those that are started by hand; one that is not offered stays', async () => {
    const { app, saved } = await open([{ type: 'automationButton', automation: 'gone', parameters: { a: 1 } }]);
    put('Automation button');
    expect(dialog().getByText(/whoever presses it/)).toBeDefined();
    await waitFor(() => expect(options('Automation').map((o) => o.textContent)).toEqual(['Close all', 'Night mode']));
    expect(button()).toHaveProperty('disabled', true);
    pick('Automation', 'a1');
    pick('level', '3');
    pick('Text in English', 'Night');
    fireEvent.click(button());
    await change('e0');
    expect(dialog().getByText(/cannot be chosen here/)).toBeDefined();
    pick('Text in English', 'Old');
    fireEvent.click(button('Apply'));
    const [old, night] = await saved();
    expect(old).toMatchObject({ automation: 'gone', parameters: { a: 1 }, text: { en: 'Old' } });
    expect(night).toMatchObject({
      type: 'automationButton',
      automation: 'a1',
      parameters: { level: 3 },
      text: { en: 'Night' },
    });
    app.unmount();
  });

  it('SYN-U-352 a chart has the recorded numbers of several devices, each with a name', async () => {
    const { app, saved } = await open();
    put('Widget');
    pick('Kind', 'chart');
    expect(button()).toHaveProperty('disabled', true);
    for (const name of ['Door 1', 'Camera 2', 'Door 1']) {
      await choose(name);
      await waitFor(() => expect(options('Property').map((o) => o.value)).toEqual(['measurement.value']));
      pick('Property', 'measurement.value');
      fireEvent.click(button('Add this line'));
    }
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    // The same one twice says nothing more.
    expect(dialog().getAllByRole('button', { name: /^Remove the line/ })).toHaveLength(2);
    pick('Name of line 2', 'Entrance');
    fireEvent.click(button());
    expect(await saved()).toEqual([
      expect.objectContaining({
        type: 'widget',
        widget: 'chart',
        series: [
          { device: 'd1', property: 'measurement.value', label: { en: 'Door 1' } },
          { device: 'd2', property: 'measurement.value', label: { en: 'Entrance' } },
        ],
      }),
    ]);
    await change((await saved())[0]?.['id'] as string);
    fireEvent.click(dialog().getByRole('button', { name: /^Remove the line .*Door 1/ }));
    fireEvent.click(button('Apply'));
    expect((await saved())[0]?.['series']).toEqual([
      { device: 'd2', property: 'measurement.value', label: { en: 'Entrance' } },
    ]);
    app.unmount();
  });

  it('SYN-U-353 a video tile and a camera view offer cameras only; a device that is written there stays', async () => {
    const { app, asked, saved } = await open([{ type: 'cameraCone', device: 'd1', azimuth: 10 }]);
    put('Widget');
    pick('Kind', 'videoTile');
    await choose('Camera 2', 'Camera');
    fireEvent.click(button());
    put('Camera view');
    fireEvent.change(dialog().getByLabelText('Camera'), { target: { value: 'Door 1' } });
    await waitFor(() => expect(asked.at(-1)?.get('text')).toBe('Door 1'));
    expect(asked.every((q) => q.get('capability') === 'video')).toBe(true);
    expect(dialog().queryByRole('button', { name: 'Door 1' })).toBeNull();
    fireEvent.click(button('Cancel'));
    await change('e0');
    await waitFor(() => expect(button('Apply')).toHaveProperty('disabled', false));
    fireEvent.click(button('Apply'));
    const [cone, tile] = await saved();
    expect(cone).toEqual({ id: 'e0', layer: 'l', type: 'cameraCone', device: 'd1', azimuth: 10 });
    expect(tile).toMatchObject({ type: 'widget', widget: 'videoTile', device: 'd2' });
    app.unmount();
  });
});
