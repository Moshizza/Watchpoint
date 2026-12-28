import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { problem } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { cameraType } from '../test-support/alarms.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { device } from '../test-support/registry.tsx';

const library = {
  types: ['ac.door', 'acme.turnstile'],
  site: [],
  smart: [],
};
const open = async (elements: object[] = [], symbols: object | Response = library) => {
  const server = planServer({ p1: planContent('p1', elements) });
  server.library = symbols;
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices/{id}': () => device('d1', 'Door 1'),
      'GET /api/v1/types/{id}/versions/{version}': () => cameraType,
    },
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  return {
    app,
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
};
const select = async (id: string) => {
  const list = await screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === id;
  });
  fireEvent.change(list);
};
const change = async (id: string) => {
  await select(id);
  fireEvent.click(within(screen.getByTestId('properties')).getByRole('button', { name: 'Change…' }));
};
const press = (name: string) => fireEvent.click(dialog().getByRole('button', { name }));

describe('symbols and icons', () => {
  it('SYN-U-084 gives a device another symbol of the library, or that of its type again; one that is gone stays', async () => {
    const { app, saved } = await open([
      { type: 'device', device: 'd1' },
      { type: 'device', device: 'd1', symbol: 'ac.door' },
      { type: 'device', device: 'd1', symbol: 'old.symbol' },
    ]);
    const symbol = () => dialog().getByLabelText<HTMLSelectElement>('Symbol');
    await change('e0');
    await waitFor(() => expect([...symbol().options].map((o) => o.value)).toEqual(['', 'ac.door', 'acme.turnstile']));
    expect(symbol().value).toBe('');
    fireEvent.change(symbol(), { target: { value: 'acme.turnstile' } });
    press('Apply');
    await change('e1');
    fireEvent.change(symbol(), { target: { value: '' } });
    press('Apply');
    await change('e2');
    expect(symbol().value).toBe('old.symbol');
    press('Apply');
    expect(await saved()).toEqual([
      { id: 'e0', layer: 'l', type: 'device', device: 'd1', symbol: 'acme.turnstile' },
      { id: 'e1', layer: 'l', type: 'device', device: 'd1' },
      { id: 'e2', layer: 'l', type: 'device', device: 'd1', symbol: 'old.symbol' },
    ]);
    app.unmount();
  });

  it('SYN-U-363 puts an icon, changes it, and gives a rule of a device one; one it does not know stays', async () => {
    const { app, saved } = await open([
      { type: 'device', device: 'd1', appearance: [{ when: { state: ['alarm'] }, icon: 'some-other' }] },
      { type: 'value', device: 'd1', property: 'occupancy.count' },
    ]);
    put('Icon');
    const add = dialog().getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    fireEvent.click(dialog().getByRole('radio', { name: 'Fire' }));
    fireEvent.click(add);
    await select('e0');
    const rules = within(screen.getByTestId('rules'));
    const edit = rules.getByRole('button', { name: /^Change rule 1/ });
    // The type of the device is read first.
    await waitFor(() => expect(edit).toHaveProperty('disabled', false));
    fireEvent.click(edit);
    expect(dialog().getByText(/some-other/)).toBeDefined();
    press('Apply');
    fireEvent.click(rules.getByRole('button', { name: 'New rule…' }));
    fireEvent.click(dialog().getByRole('radio', { name: 'Open door' }));
    press('Apply');
    // Only a device has a symbol whose place it takes.
    await select('e1');
    const another = within(screen.getByTestId('rules')).getByRole('button', { name: 'New rule…' });
    await waitFor(() => expect(another).toHaveProperty('disabled', false));
    fireEvent.click(another);
    expect(dialog().queryByRole('radio')).toBeNull();
    press('Cancel');
    const [first, , icon] = await saved();
    expect(first?.['appearance']).toEqual([
      { when: { state: ['alarm'] }, icon: 'some-other' },
      { when: { state: ['alarm'] }, icon: 'door-open' },
    ]);
    expect(icon).toMatchObject({ type: 'icon', icon: 'flame' });
    app.unmount();
  });

  it('SYN-U-364 without the library a device keeps its symbol', async () => {
    const { app } = await open(
      [{ type: 'device', device: 'd1', symbol: 'ac.door' }],
      problem(503, 'common.unavailable'),
    );
    await change('e0');
    expect(await dialog().findByText(/symbols could not be read/)).toBeDefined();
    expect(dialog().getByLabelText('Symbol')).toHaveProperty('value', 'ac.door');
    press('Apply');
    app.unmount();
  });
});
