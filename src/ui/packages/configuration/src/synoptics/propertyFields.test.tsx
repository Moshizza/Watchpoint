import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';

const open = async (elements: object[]) => {
  const server = planServer({ p1: planContent('p1', elements), p2: planContent('p2', [], 'Roof') });
  server.addresses = { items: ['https://maps.example/'], links: ['https://maps.example/'] };
  const app = await renderPlans(server, '/config/synoptics/p1');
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
const list = () => screen.getByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
const select = (...ids: string[]) => {
  [...list().options].forEach((option) => {
    option.selected = ids.includes(option.value);
  });
  fireEvent.change(list());
};
const fields = () => within(screen.getByTestId('properties'));
const write = (label: string, value: string) => {
  const field = fields().getByLabelText(label);
  fireEvent.change(field, { target: { value } });
  fireEvent.blur(field);
};

describe('the properties beside the drawing', () => {
  it('SYN-U-320 sets the properties of one element, takes them off again, and refuses what makes no sense', async () => {
    const { app, saved } = await open([{ type: 'shape', shape: 'rect', w: 50, h: 50, later: 'kept' }]);
    expect(screen.queryByTestId('properties')).toBeNull();
    select('e0');
    expect((await axe.run(screen.getByTestId('properties'))).violations).toEqual([]);
    write('Fill', '#AABBCC');
    write('Line', 'red');
    write('Line width', '2,5');
    write('Line width', '-3');
    write('Shown from zoom (%)', '50');
    write('Shown up to zoom (%)', '40');
    expect(await saved()).toEqual([
      expect.objectContaining({ fill: '#AABBCC', strokeWidth: 2.5, minZoom: 0.5, later: 'kept' }),
    ]);
    expect((await saved())[0]).not.toHaveProperty('stroke');
    // Up to 40 would hide it at every zoom.
    expect((await saved())[0]).not.toHaveProperty('maxZoom');
    write('Fill', '');
    write('Shown from zoom (%)', '');
    const [after] = await saved();
    expect(after).not.toHaveProperty('fill');
    expect(after).not.toHaveProperty('minZoom');
    app.unmount();
  });

  it('SYN-U-335 a value that is refused is said beside its field, with what is allowed, until another one is written', async () => {
    const { app } = await open([
      { type: 'text', text: { en: 'A' } },
      { type: 'text', text: { en: 'B' }, maxZoom: 0.5 },
    ]);
    select('e0');
    const field = (label: string) => fields().getByLabelText<HTMLInputElement>(label);
    const said = (label: string) => {
      const id = field(label).getAttribute('aria-describedby') ?? '';
      return field(label).getAttribute('aria-invalid') === 'true'
        ? document.getElementById(id)?.textContent
        : undefined;
    };
    write('Letter size', '0');
    expect(said('Letter size')).toMatch(/1 .*100,000/);
    // What was written stands there, to be put right; what is on the plan is as it was.
    expect(field('Letter size').value).toBe('0');
    write('Letter size', 'large');
    expect(said('Letter size')).toMatch(/number/);
    write('Letter size', '20');
    expect(said('Letter size')).toBeUndefined();
    write('Colour', 'red');
    expect(said('Colour')).toContain('#RRGGBB');
    fireEvent.keyDown(field('Colour'), { key: 'Escape' });
    expect([said('Colour'), field('Colour').value]).toEqual([undefined, '']);
    write('Shown up to zoom (%)', '80');
    write('Shown from zoom (%)', '90');
    expect(said('Shown from zoom (%)')).toMatch(/lower/);
    select('e0', 'e1');
    // It fits the first one and not the second.
    write('Shown from zoom (%)', '60');
    expect(said('Shown from zoom (%)')).toMatch(/one of/);
    app.unmount();
  });

  it('SYN-U-336 a link to what the dialog does not offer keeps its target until another one is chosen', async () => {
    const target = { workspace: 'w1' };
    const { app, saved } = await open([{ type: 'link', target, text: { en: 'Desk' } }]);
    const change = () => {
      select('e0');
      fireEvent.click(screen.getByRole('button', { name: 'Change…' }));
      return within(screen.getByRole('dialog'));
    };
    let dialog = change();
    expect(dialog.getByText(/cannot be chosen here/)).toBeDefined();
    fireEvent.change(dialog.getByLabelText('Text in English'), { target: { value: 'My desk' } });
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    expect((await saved())[0]).toMatchObject({ target, text: { en: 'My desk' } });
    dialog = change();
    await waitFor(() => expect(dialog.getByLabelText<HTMLSelectElement>('Plan').options).toHaveLength(2));
    fireEvent.change(dialog.getByLabelText('Plan'), { target: { value: 'p2' } });
    expect(dialog.queryByText(/cannot be chosen here/)).toBeNull();
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    expect((await saved())[0]?.['target']).toEqual({ synoptic: 'p2' });
    app.unmount();
  });

  it('SYN-U-328 a name is written in several languages as one step, and is gone when all of them are empty', async () => {
    const { app, saved } = await open([
      {
        type: 'zone',
        points: [
          [0, 0],
          [9, 0],
          [9, 9],
        ],
      },
    ]);
    select('e0');
    write('Name in English', 'Hall');
    write('Name in French', ' Salle ');
    expect((await saved())[0]?.['label']).toEqual({ en: 'Hall', fr: 'Salle' });
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect((await saved())[0]).not.toHaveProperty('label');
    write('Name in English', 'Hall');
    write('Name in English', '');
    expect((await saved())[0]).not.toHaveProperty('label');
    app.unmount();
  });

  it('SYN-U-321 of several elements says which values differ, and sets one for all as one step', async () => {
    const { app, saved } = await open([
      { type: 'text', text: { en: 'A' }, weight: 'bold' },
      { type: 'text', text: { en: 'B' }, fontSize: 30 },
    ]);
    select('e0', 'e1');
    const weight = () => fields().getByLabelText<HTMLSelectElement>('Weight');
    expect(weight().value).toBe('');
    expect(fields().getByLabelText('Letter size')).toHaveProperty('placeholder', 'Different');
    fireEvent.change(weight(), { target: { value: 'bold' } });
    write('Letter size', '24');
    expect((await saved()).map((e) => [e['weight'], e['fontSize']])).toEqual([
      ['bold', 24],
      ['bold', 24],
    ]);
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect((await saved()).map((e) => e['fontSize'])).toEqual([undefined, 30]);
    // One that differs and is only looked at stays as it is.
    fireEvent.focus(fields().getByLabelText('Letter size'));
    fireEvent.blur(fields().getByLabelText('Letter size'));
    expect((await saved()).map((e) => e['fontSize'])).toEqual([undefined, 30]);
    app.unmount();
  });

  it('SYN-U-322 a text, a link and a widget are changed in the dialog that made them, beginning with what they are', async () => {
    const { app, saved } = await open([
      { type: 'text', text: { en: 'Hall', ar: 'قاعة' } },
      { type: 'link', target: { url: 'https://maps.example/a' }, text: { en: 'Map' } },
      { type: 'widget', widget: 'text', text: { en: 'Note' } },
      { type: 'widget', widget: 'chart', series: [{ device: 'd1', property: 'a.b' }] },
    ]);
    const change = (id: string) => {
      select(id);
      fireEvent.click(screen.getByRole('button', { name: 'Change…' }));
      return within(screen.getByRole('dialog'));
    };
    const type = (field: HTMLElement, value: string) => fireEvent.change(field, { target: { value } });
    let dialog = change('e0');
    expect(dialog.getByLabelText('Text in Arabic')).toHaveProperty('value', 'قاعة');
    type(dialog.getByLabelText('Text in English'), 'Lobby');
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    dialog = change('e1');
    expect(dialog.getByLabelText('Address')).toHaveProperty('value', 'https://maps.example/a');
    type(dialog.getByLabelText('Leads to'), 'synoptic');
    await waitFor(() => expect(dialog.getByLabelText<HTMLSelectElement>('Plan').options).toHaveLength(2));
    type(dialog.getByLabelText('Plan'), 'p2');
    // Its words are taken off.
    type(dialog.getByLabelText('Text in English'), '');
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    dialog = change('e2');
    expect(dialog.getByLabelText('Kind')).toHaveProperty('value', 'text');
    type(dialog.getByLabelText('Kind'), 'clock');
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    select('e3');
    expect(screen.queryByRole('button', { name: 'Change…' })).toBeNull();
    const [text, link, widget] = await saved();
    expect(text).toEqual({ id: 'e0', layer: 'l', type: 'text', text: { en: 'Lobby', ar: 'قاعة' } });
    expect(link).toEqual({ id: 'e1', layer: 'l', type: 'link', target: { synoptic: 'p2' } });
    expect(widget).toEqual({ id: 'e2', layer: 'l', type: 'widget', widget: 'clock' });
    app.unmount();
  });

  it('SYN-U-329 a list for several places keeps all of them unless another one is chosen, and says that it has more', async () => {
    const filter = { locations: ['loc-1', 'loc-2'], devices: ['d1'] };
    const { app, saved } = await open([{ type: 'widget', widget: 'alarmList', filter }]);
    const change = () => {
      select('e0');
      fireEvent.click(screen.getByRole('button', { name: 'Change…' }));
      return within(screen.getByRole('dialog'));
    };
    let dialog = change();
    expect(dialog.getByText(/more places or devices/)).toBeDefined();
    fireEvent.change(dialog.getByLabelText('Kind'), { target: { value: 'eventList' } });
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    expect((await saved())[0]).toMatchObject({ widget: 'eventList', filter });
    dialog = change();
    fireEvent.change(dialog.getByLabelText('Location'), { target: { value: '' } });
    expect(dialog.queryByText(/more places or devices/)).toBeNull();
    fireEvent.click(dialog.getByRole('button', { name: 'Apply' }));
    expect((await saved())[0]).not.toHaveProperty('filter');
    app.unmount();
  });

  it('SYN-U-327 the list tells devices and widgets apart by their names, and a name given on the plan comes first', async () => {
    const { app } = await open([
      { type: 'device', device: 'd1' },
      { type: 'device', device: 'd2', label: { en: 'Main door' } },
      { type: 'widget', widget: 'clock' },
      { type: 'widget', widget: 'videoTile' },
    ]);
    const names = () => [...list().options].map((o) => o.textContent);
    expect(names()).toEqual(['Device', 'Device · Main door', 'Widget · Clock', 'Widget · Video tile']);
    await waitFor(() => expect(app.live.subscriptions.has('devices')).toBe(true));
    act(() =>
      app.live.emitSnapshot(
        'devices',
        [
          {
            id: 'd1',
            displayName: 'Reader north',
            typeId: 'a.b',
            overall: 'normal',
            serverUnavailable: false,
            health: { connectivity: 'online' },
            properties: {},
          },
        ],
        1,
      ),
    );
    await waitFor(() => expect(names()[0]).toBe('Device · Reader north'));
    app.unmount();
  });
});
