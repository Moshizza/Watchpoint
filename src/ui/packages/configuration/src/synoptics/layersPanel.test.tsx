import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';

const layers = [
  { id: 'l', name: { en: 'Walls' } },
  { id: 'k', name: { en: 'Doors' } },
];
const zone = {
  type: 'zone',
  x: 10,
  y: 20,
  points: [
    [0, 0],
    [40, 0],
    [40, 30],
  ],
};
const part = (name: 'Elements' | 'Layers') => fireEvent.click(screen.getByRole('tab', { name }));
const open = async (elements: object[], first: 'Elements' | 'Layers' = 'Layers') => {
  const server = planServer({ p1: { ...planContent('p1', elements), layers } });
  const app = await renderPlans(server, '/config/synoptics/p1');
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  part(first);
  return {
    app,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return server.writes.at(-1)?.content as {
        layers: Record<string, unknown>[];
        elements: Record<string, unknown>[];
      };
    },
  };
};
const panel = () => within(screen.getByRole('group', { name: /^Layers/ }));
/** The names of the layers stand between marks that keep their direction. */
const called = (name: string) => (said: string) => said.replaceAll(/[\u2068\u2069]/g, '') === name;
const press = (name: string) => fireEvent.click(panel().getByRole('button', { name: called(name) }));
const listed = () =>
  panel()
    .getAllByRole('listitem')
    .map((item) => item.dataset['layer']);
const select = (id: string) => {
  const list = screen.getByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === id;
  });
  fireEvent.change(list);
};

describe('the panel of the layers', () => {
  it('SYN-U-305 lists the uppermost first, orders, hides, locks and removes by button', async () => {
    const { app, saved } = await open([{ type: 'text', text: { en: 'A' } }]);
    expect(listed()).toEqual(['k', 'l']);
    expect((await axe.run(screen.getByRole('group', { name: /^Layers/ }))).violations).toEqual([]);
    expect(panel().getByRole('button', { name: called('Move Doors up') })).toHaveProperty('disabled', true);
    press('Move Doors down');
    expect(listed()).toEqual(['l', 'k']);
    // Somebody's elements are on it: it cannot go with them.
    expect(panel().getByRole('button', { name: called('Remove Walls') })).toHaveProperty('disabled', true);
    press('Remove Doors');
    expect(listed()).toEqual(['l']);
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    press('Show Doors');
    press('Lock Walls');
    expect(
      panel()
        .getByRole('button', { name: called('Lock Walls') })
        .getAttribute('aria-pressed'),
    ).toBe('true');
    expect((await saved()).layers).toEqual([
      { id: 'k', name: { en: 'Doors' }, visible: false },
      { id: 'l', name: { en: 'Walls' }, locked: true },
    ]);
    app.unmount();
  });

  it('SYN-U-306 a layer has a name and a range of zoom, and one that makes no sense is not taken', async () => {
    const { app, saved } = await open([]);
    press('New layer…');
    const dialog = within(screen.getByRole('dialog'));
    const [from, to] = [dialog.getByLabelText('Shown from zoom (%)'), dialog.getByLabelText('Shown up to zoom (%)')];
    const done = dialog.getByRole('button', { name: 'Apply' });
    const type = (field: HTMLElement, value: string) => fireEvent.change(field, { target: { value } });
    expect(done).toHaveProperty('disabled', true);
    type(dialog.getByLabelText('Name in English'), 'Labels');
    for (const [low, high] of [
      ['200', '50'],
      ['-5', ''],
      ['a', ''],
    ] as const) {
      type(from, low);
      type(to, high);
      expect(done).toHaveProperty('disabled', true);
    }
    // A comma, as many write it.
    type(from, '12,5');
    type(to, '');
    fireEvent.click(done);
    press('Change Labels…');
    const again = within(screen.getByRole('dialog'));
    expect(again.getByLabelText('Shown from zoom (%)')).toHaveProperty('value', '12.5');
    type(again.getByLabelText('Shown from zoom (%)'), '');
    type(again.getByLabelText('Shown up to zoom (%)'), '150');
    fireEvent.click(again.getByRole('button', { name: 'Apply' }));
    expect((await saved()).layers.at(-1)).toEqual({
      id: expect.any(String) as string,
      name: { en: 'Labels' },
      maxZoom: 1.5,
    });
    app.unmount();
  });

  it('SYN-U-307 what is selected goes to another layer that is free', async () => {
    const { app, saved } = await open([{ type: 'text', text: { en: 'A' } }], 'Elements');
    expect(screen.queryByLabelText('On the layer')).toBeNull();
    select('e0');
    const layer = () => screen.getByLabelText<HTMLSelectElement>('On the layer');
    expect(layer().value).toBe('l');
    fireEvent.change(layer(), { target: { value: 'k' } });
    expect(layer().value).toBe('k');
    expect((await saved()).elements[0]?.['layer']).toBe('k');
    part('Layers');
    press('Lock Walls');
    part('Elements');
    expect([...layer().options].filter((o) => o.disabled).map((o) => o.value)).toEqual(['l']);
    app.unmount();
  });

  it('SYN-U-308 a corner is moved, added and removed by numbers and buttons', async () => {
    const { app, saved } = await open([zone], 'Elements');
    select('e0');
    const corners = within(screen.getByTestId('corners'));
    const field = (label: string) => corners.getByLabelText<HTMLInputElement>(label);
    expect(corners.getByRole('button', { name: 'Remove the corner' })).toHaveProperty('disabled', true);
    fireEvent.change(field('Corner'), { target: { value: '1' } });
    expect([field('Corner X').value, field('Corner Y').value]).toEqual(['50', '20']);
    fireEvent.change(field('Corner X'), { target: { value: '60' } });
    fireEvent.blur(field('Corner X'));
    // The new one is chosen, to be moved at once.
    fireEvent.click(corners.getByRole('button', { name: 'Add a corner after it' }));
    expect(field('Corner').value).toBe('2');
    fireEvent.click(corners.getByRole('button', { name: 'Remove the corner' }));
    expect((await saved()).elements[0]?.['points']).toEqual([
      [0, 0],
      [50, 0],
      [40, 30],
    ]);
    app.unmount();
  });
});
