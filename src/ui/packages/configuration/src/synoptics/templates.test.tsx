import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { planServer, renderPlans } from '../test-support/plans.tsx';
import { locationsData } from '../test-support/registry.tsx';
import { snapperOf } from './snapping.ts';
import { childrenOfPlace, planOf, textOfName, type Template } from './templates.ts';

type Fields = Record<string, unknown> & { x: number; y: number; w: number; h: number };
const some = (count: number) =>
  locationsData
    .slice(0, 1)
    .flatMap((one) => Array.from({ length: count }, (_, i) => ({ ...one, id: `room${i}`, sortOrder: count - i })));
const made = (template: Template, more: object = {}, children = childrenOfPlace(locationsData, 'campus')) =>
  planOf(
    template,
    { name: { en: 'New' }, location: 'campus', width: 1600, height: 1000, ...more },
    { id: 'p', layerName: { en: 'Plan' }, children },
  );
const parts = (document: ReturnType<typeof made>, type: string) =>
  document.elements.filter((e) => e.type === type) as unknown as Fields[];

const open = async () => {
  const server = planServer({});
  const app = await renderPlans(server, '/config/synoptics', {
    routes: { 'GET /api/v1/locations': () => ({ items: locationsData, nextCursor: null }) },
  });
  fireEvent.click(await screen.findByRole('button', { name: 'New plan' }));
  const dialog = within(await screen.findByTestId('plan-dialog'));
  await dialog.findByRole('option', { name: /Building A$/ });
  return { app, server, dialog, create: dialog.getByRole<HTMLButtonElement>('button', { name: 'Create' }) };
};
const text = (element: HTMLElement) => element.textContent.replace(/[\u2066-\u2069]/g, '');

describe('the templates of a new plan', () => {
  it('SYN-U-096 an empty plan is what is offered first, and says what is missing', async () => {
    const { app, server, dialog, create } = await open();
    expect(dialog.getByRole('radio', { name: /^An empty plan/ })).toHaveProperty('checked', true);
    expect(dialog.getAllByRole('status').map(text)).toEqual(['Still missing: Name.']);
    expect(create.disabled).toBe(true);
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    fireEvent.change(dialog.getByLabelText('Name in English'), { target: { value: 'Cellar' } });
    fireEvent.click(create);
    await screen.findByRole('heading', { name: 'Cellar' });
    expect(server.writes[0]?.content).toMatchObject({ kind: 'plan', elements: [] });
    app.unmount();
  });

  it('SYN-U-097 a dashboard has twelve columns, with widgets on them that do not cover each other', () => {
    const document = made('dashboard', { width: 1200, height: 800 });
    expect(document).toMatchObject({ kind: 'dashboard', grid: { columns: 12, rowHeight: 80 } });
    const widgets = parts(document, 'widget');
    expect(widgets.map((w) => w['widget'])).toEqual(['stateCounters', 'clock', 'alarmList', 'eventList']);
    expect(widgets.flatMap((w) => [w.x % 100, w.w % 100, w.y % 80, w.h % 80]).every((rest) => rest === 0)).toBe(true);
    // The whole of it, once.
    expect(widgets.reduce((sum, w) => sum + w.w * w.h, 0)).toBe(1200 * 800);
    expect(widgets[2]?.['filter']).toEqual({ locations: ['campus'] });
    // Without a place there is nothing to count.
    const free = parts(made('dashboard', { location: undefined }), 'widget');
    expect(free.map((w) => w['widget'])).toEqual(['clock', 'alarmList', 'eventList']);
    expect(free.some((w) => 'filter' in w)).toBe(false);
  });

  it('SYN-U-097 what is moved on a dashboard goes to its columns and rows, unless they are switched off', async () => {
    const snap = snapperOf([], { snap: false, grid: { x: 160, y: 80 } });
    expect(snap.point({ x: 250, y: 130 }, 5)).toMatchObject({ x: 320, y: 160 });
    const { app, server, dialog, create } = await open();
    fireEvent.click(dialog.getByRole('radio', { name: /^A dashboard/ }));
    fireEvent.change(dialog.getByLabelText('Name in English'), { target: { value: 'Desk' } });
    expect(dialog.getByLabelText('Width')).toHaveProperty('value', '1200');
    fireEvent.click(create);
    await screen.findByRole('heading', { name: 'Desk' });
    expect(server.writes[0]?.content).toMatchObject({ kind: 'dashboard', canvas: { width: 1200, height: 800 } });
    const columns = await screen.findByRole<HTMLInputElement>('checkbox', { name: 'Columns of the dashboard' });
    expect(columns.checked).toBe(true);
    expect(screen.queryByRole('checkbox', { name: 'Grid' })).toBeNull();
    fireEvent.click(columns);
    expect(columns.checked).toBe(false);
    app.unmount();
  });

  it('SYN-U-098 a building has a zone with its name for each place directly under it, inside the plan', () => {
    const zones = parts(made('building'), 'zone');
    // Not what stands deeper.
    expect(zones.map((z) => [z['location'], z['onClick'], z['label']])).toEqual([
      ['bldg', 'navigate', { en: 'Building A' }],
      ['store', 'navigate', { en: 'Store' }],
    ]);
    expect(textOfName({ default: 'Halle', translations: { fr: 'Salle' } })).toEqual({ en: 'Halle', fr: 'Salle' });
    for (const count of [1, 7, 300]) {
      const document = made('building', {}, some(count));
      const boxes = parts(document, 'zone').map((z) => {
        const [w, h] = (z['points'] as [number, number][]).reduce((a, b) => [
          Math.max(a[0], b[0]),
          Math.max(a[1], b[1]),
        ]);
        return { left: z.x, top: z.y, right: z.x + w, bottom: z.y + h };
      });
      expect(boxes).toHaveLength(count);
      expect(boxes.every((b) => b.left >= 0 && b.top > 0 && b.right <= 1600 && b.bottom <= 1000)).toBe(true);
      const cover = boxes.some((a, i) =>
        boxes.some((b, j) => i < j && a.left < b.right && b.left < a.right && a.top < b.bottom && b.top < a.bottom),
      );
      expect(cover).toBe(false);
      expect(parts(document, 'text')).toHaveLength(count + 1);
    }
    // In the order of the registry.
    expect(
      childrenOfPlace(
        some(3).map((one) => ({ ...one, parentId: 'x' })),
        'x',
      ).map((one) => one.id),
    ).toEqual(['room2', 'room1', 'room0']);
  });

  it('SYN-U-098 a building asks for its place, and is not made of one with nothing under it', async () => {
    const { app, server, dialog, create } = await open();
    fireEvent.click(dialog.getByRole('radio', { name: /^An overview of a building/ }));
    fireEvent.change(dialog.getByLabelText('Name in English'), { target: { value: 'Campus' } });
    expect(dialog.getAllByRole('status').map(text)).toEqual(['Still missing: Location.']);
    const place = dialog.getByRole('combobox', { name: 'Location *' });
    fireEvent.change(place, { target: { value: 'store' } });
    expect(dialog.getByText('There is no place under it that you may see.')).toBeDefined();
    expect(create.disabled).toBe(true);
    fireEvent.change(place, { target: { value: 'campus' } });
    expect(dialog.getAllByRole('status').map(text)).toEqual(['2 zones']);
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    fireEvent.click(create);
    await screen.findByRole('heading', { name: 'Campus' });
    await waitFor(() => expect(server.writes).toHaveLength(1));
    const { elements } = server.writes[0]?.content as { elements: { type: string }[] };
    expect(elements.filter((e) => e.type === 'zone')).toHaveLength(2);
    app.unmount();
  });
});
