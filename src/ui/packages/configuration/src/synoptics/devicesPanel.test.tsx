import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it, vi } from 'vitest';
import type { Handler } from '@watchpoint/operation/testing';
import { device, devicesData, filterDevices, locationsData } from '../test-support/registry.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';

// Fewer than on a site: a thousand rows take a slow machine seconds to draw, and say no more.
vi.mock('./limits.ts', () => ({ mostShown: 10 }));

const routes: Record<string, Handler> = {
  'GET /api/v1/locations': () => ({ items: locationsData, nextCursor: null }),
  'GET /api/v1/devices': ({ url }) => ({ items: filterDevices(devicesData, url), nextCursor: null }),
};
const open = async (
  elements: object[] = [{ type: 'device', device: 'd1', x: 100, y: 100 }],
  options: { storage?: Record<string, string>; routes?: Record<string, Handler> } = {},
) => {
  const server = planServer({ p1: planContent('p1', elements) });
  const app = await renderPlans(server, '/config/synoptics/p1', {
    ...options,
    routes: { ...routes, ...options.routes },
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
const tab = (name: string) => screen.getByRole('tab', { name });
const devices = async () => {
  fireEvent.click(tab('Devices'));
  await screen.findByRole('checkbox', { name: 'Door 2' });
  return within(screen.getByRole('tabpanel'));
};
const row = (name: string) => screen.getByRole('checkbox', { name }).closest('li') as HTMLElement;
const names = () =>
  within(screen.getByRole('tabpanel'))
    .getAllByRole('listitem')
    .map((i) => i.dataset['device']);
const tick = (name: string) => fireEvent.click(screen.getByRole('checkbox', { name }));

describe('the panel of the devices', () => {
  it('SYN-U-313 ticks what is on the plan and shows only the others of a place when asked', async () => {
    const { app } = await open();
    const panel = await devices();
    expect(names()).toEqual(['d1', 'd2', 'd3']);
    expect(within(row('Camera 1')).getByText('On the plan')).toBeDefined();
    // It is there: it cannot be chosen to be put there again.
    expect(screen.getByRole('checkbox', { name: 'Camera 1' })).toHaveProperty('disabled', true);
    expect((await axe.run(screen.getByRole('tabpanel'))).violations).toEqual([]);
    fireEvent.click(panel.getByRole('checkbox', { name: 'Only those not on the plan' }));
    expect(names()).toEqual(['d2', 'd3']);
    fireEvent.change(panel.getByLabelText('Location'), { target: { value: 'store' } });
    await waitFor(() => expect(names()).toEqual(['d2']));
    app.unmount();
  });

  it('SYN-U-314 puts those chosen in a row into the middle, selects them, and ticks them', async () => {
    const { app, saved } = await open();
    const panel = await devices();
    const put = panel.getByRole('button', { name: 'Put in a row' });
    expect(put).toHaveProperty('disabled', true);
    tick('Door 2');
    tick('Camera 3');
    fireEvent.click(put);
    expect(within(row('Door 2')).getByText('On the plan')).toBeDefined();
    expect(put).toHaveProperty('disabled', true);
    fireEvent.click(tab('Elements'));
    const list = screen.getByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
    expect([...list.options].map((o) => o.selected)).toEqual([false, true, true]);
    const [, first, second] = await saved();
    expect(first).toMatchObject({ type: 'device', device: 'd2', layer: 'l' });
    expect(second).toMatchObject({ device: 'd3', y: first?.['y'] });
    expect(Number(second?.['x']) - Number(first?.['x'])).toBe(64);
    // One step, for all of them.
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(list.options).toHaveLength(1);
    app.unmount();
  });

  it('SYN-U-073 a device dragged onto the plan stands where it was let go, one of several with the others', async () => {
    const { app, saved } = await open([]);
    await devices();
    const kept = new Map<string, string>();
    const dataTransfer = {
      setData: (type: string, value: string) => kept.set(type, value),
      getData: (type: string) => kept.get(type) ?? '',
      get types() {
        return [...kept.keys()];
      },
      effectAllowed: '',
      dropEffect: '',
    };
    const canvas = screen.getByTestId('editor-canvas');
    const drag = (name: string, clientX: number, clientY: number) => {
      fireEvent.dragStart(row(name), { dataTransfer });
      // Allowed there: without that the browser drops nothing.
      expect(fireEvent.dragOver(canvas, { dataTransfer })).toBe(false);
      const drop = new Event('drop', { bubbles: true, cancelable: true });
      canvas.dispatchEvent(Object.assign(drop, { clientX, clientY, dataTransfer }));
    };
    drag('Camera 1', 300, 200);
    await waitFor(() => expect(within(row('Camera 1')).queryByText('On the plan')).not.toBeNull());
    tick('Door 2');
    tick('Camera 3');
    drag('Camera 3', 500, 400);
    // It was let go here, also when its row does not say so. What comes from elsewhere is not taken.
    expect(fireEvent.dragOver(canvas, { dataTransfer })).toBe(true);
    expect(fireEvent.dragOver(canvas, { dataTransfer: { types: ['Files'] } })).toBe(true);
    const drop = new Event('drop', { bubbles: true, cancelable: true });
    canvas.dispatchEvent(Object.assign(drop, { clientX: 1, clientY: 1, dataTransfer }));
    const elements = await saved();
    expect(elements.map((e) => e['device'])).toEqual(['d1', 'd2', 'd3']);
    expect(elements[1]?.['y']).toBe(elements[2]?.['y']);
    app.unmount();
  });

  it('SYN-U-315 takes positions from a file: says what it will do and what it cannot, then does it as one step', async () => {
    const { app, saved } = await open();
    const panel = await devices();
    fireEvent.click(panel.getByRole('button', { name: 'Positions from a file…' }));
    const dialog = within(screen.getByRole('dialog'));
    const apply = dialog.getByRole('button', { name: 'Apply' });
    expect(apply).toHaveProperty('disabled', true);
    const file = new File(['device,x,y\nd1,300,310\nnative-d2,20,30\nnobody,1,1\n'], 'places.csv', {
      type: 'text/csv',
    });
    fireEvent.change(dialog.getByLabelText(/^File/), { target: { files: [file] } });
    expect((await dialog.findByTestId('positions-found')).textContent).toMatch(/1 .*moved.*1 .*added/);
    expect(dialog.getByRole('listitem').textContent?.replaceAll(/[\u2068\u2069]/g, '')).toContain('Line 4: nobody');
    fireEvent.click(apply);
    expect(await saved()).toEqual([
      expect.objectContaining({ id: 'e0', device: 'd1', x: 300, y: 310 }),
      expect.objectContaining({ device: 'd2', x: 20, y: 30 }),
    ]);
    app.unmount();
  });

  it('SYN-U-324 looks for what is not on the plan among all devices, and says how many it shows', async () => {
    const many = Array.from({ length: 25 }, (_, i) => device(`m${String(i)}`, `Door ${String(i)}`));
    // The first 12 are on the plan.
    const placed = many.slice(0, 12).map((d) => ({ type: 'device', device: d.id }));
    const pages: string[] = [];
    const { app } = await open(placed, {
      routes: {
        'GET /api/v1/devices': ({ url }) => {
          const from = Number(url.searchParams.get('cursor') ?? 0);
          pages.push(String(from));
          const to = from + 10;
          return { items: many.slice(from, to), nextCursor: to < many.length ? String(to) : null };
        },
      },
    });
    fireEvent.click(tab('Devices'));
    expect(await screen.findByText(/^The first 10 devices/)).toBeDefined();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Only those not on the plan' }));
    expect(await screen.findByText(/^The first 10 devices that are not on the plan/)).toBeDefined();
    expect([names()[0], names().length]).toEqual(['m12', 10]);
    app.unmount();
  });

  it('SYN-U-325 a file or a site too large to be read whole is said, not read in part', async () => {
    const { app } = await open([], {
      routes: {
        'GET /api/v1/devices': () => ({
          items: Array.from({ length: 1_000 }, (_, i) => device(`m${String(i)}`, 'D')),
          nextCursor: 'more',
        }),
      },
    });
    fireEvent.click(tab('Devices'));
    fireEvent.click(await screen.findByRole('button', { name: 'Positions from a file…' }));
    const dialog = within(screen.getByRole('dialog'));
    const choose = (text: string) =>
      fireEvent.change(dialog.getByLabelText(/^File/), { target: { files: [new File([text], 'a.csv')] } });
    choose('m1,1,1\n');
    expect((await dialog.findByRole('alert')).textContent).toContain('more than 20,000 devices');
    choose('m1,1,1\n'.repeat(20_001));
    await waitFor(() => expect(dialog.getByRole('alert').textContent).toContain('more than 20,000 lines'));
    expect(dialog.queryByTestId('positions-found')).toBeNull();
    expect(dialog.getByRole('button', { name: 'Apply' })).toHaveProperty('disabled', true);
    app.unmount();
  });

  it('SYN-U-316 the side panel has parts, one at a time, and opens with the one of last time', async () => {
    const { app } = await open();
    expect(tab('Elements').getAttribute('aria-selected')).toBe('true');
    fireEvent.keyDown(tab('Elements'), { key: 'ArrowRight' });
    await waitFor(() => expect(tab('Devices').getAttribute('aria-selected')).toBe('true'));
    expect(document.activeElement).toBe(tab('Devices'));
    fireEvent.keyDown(tab('Devices'), { key: 'End' });
    expect(await screen.findByRole('group', { name: /^Layers/ })).toBeDefined();
    expect(screen.queryByRole('listbox', { name: /^Elements/ })).toBeNull();
    const kept = Object.fromEntries(app.storage.data.entries());
    app.unmount();
    const { app: again } = await open(undefined, { storage: kept });
    expect(tab('Layers').getAttribute('aria-selected')).toBe('true');
    again.unmount();
  });
});
