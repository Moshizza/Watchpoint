import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import Konva from 'konva';
import { describe, expect, it, vi } from 'vitest';
import { problem } from '@watchpoint/operation/testing';
import { draftOf, summaryOf } from '../test-support/fixtures.tsx';
import { planContent, planPermissions, planServer, renderPlans } from '../test-support/plans.tsx';
import { lockRenewMs } from '../forms/useSoftLock.ts';
import { planType } from './planStore.ts';

const text = (x: number, more: object = {}) => ({ type: 'text', x, y: 10, text: { en: 'Hall' }, ...more });
const site = () => ({ p1: planContent('p1', [text(10), text(200, { text: { en: 'Stairs' }, later: 'kept' })]) });

const elements = () => screen.findByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
const choose = async (...ids: string[]) => {
  const list = await elements();
  [...list.options].forEach((option) => {
    option.selected = ids.includes(option.value);
  });
  fireEvent.change(list);
};
/** The ids of the selected elements. */
const chosen = async () => [...(await elements()).options].flatMap((o) => (o.selected ? [o.value] : []));
const drawing = () => screen.getByTestId('editor-canvas');
const status = () => screen.getByTestId('save-status').dataset['status'];
const editable = async () => {
  await elements();
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
};
/** Moves the first element by so many units with the arrow key. */
const nudge = async (times = 1) => {
  await editable();
  await choose('e0');
  for (let i = 0; i < times; i += 1) {
    fireEvent.keyDown(drawing(), { key: 'ArrowRight' });
  }
};
const save = async () => {
  fireEvent.click(screen.getByRole('button', { name: 'Save' }));
  await waitFor(() => expect(status()).toBe('saved'));
};
/** A click on the drawing, where there is no element. */
const click = (clientX: number, clientY: number) => {
  drawing().setPointerCapture = () => undefined;
  for (const type of ['pointerdown', 'pointerup']) {
    fireEvent(drawing(), Object.assign(new MouseEvent(type, { clientX, clientY, bubbles: true }), { pointerId: 1 }));
  }
};
const xOf = (content: unknown, i = 0) => (content as { elements: { x: number }[] }).elements[i]?.x;

describe('the editor of a plan', () => {
  it('SYN-U-235 moves an element by key, undoes it, and saves the whole document with what nobody knows', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await nudge(3);
    expect(status()).toBe('unsaved');
    fireEvent.keyDown(drawing(), { key: 'z', ctrlKey: true });
    expect(status()).toBe('saved');
    fireEvent.click(screen.getByRole('button', { name: 'Redo' }));
    await save();
    const expected = site().p1;
    expect(server.writes.map((w) => w.content)).toEqual([
      { ...expected, elements: [{ ...expected.elements[0], x: 13 }, expected.elements[1]] },
    ]);
    app.unmount();
  });

  it('SYN-U-236 changes place, size and turn by numbers', async () => {
    const server = planServer({
      p1: planContent('p1', [{ type: 'shape', shape: 'rect', x: 0, y: 0, w: 100, h: 50, rotation: 90 }]),
    });
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    await choose('e0');
    const set = (label: string, value: string) => {
      const field = within(screen.getByTestId('geometry')).getByLabelText(label);
      fireEvent.change(field, { target: { value } });
      fireEvent.blur(field);
    };
    set('Width', '140');
    set('Height', '60');
    // With a comma too.
    set('X', '7,5');
    set('Y', 'nothing');
    await save();
    expect((server.writes.at(-1)?.content as { elements: object[] }).elements[0]).toMatchObject({
      x: 7.5,
      y: 0,
      w: 140,
      h: 60,
      rotation: 90,
    });
    set('Rotation (degrees)', '0');
    await save();
    // Around its middle, which stays where it is.
    expect((server.writes.at(-1)?.content as { elements: object[] }).elements[0]).toMatchObject({
      x: -92.5,
      y: 40,
      rotation: 0,
    });
    app.unmount();
  });

  it('SYN-U-237 without a draft the plan can only be looked at: no lock is taken and nothing is written', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1', { noDraft: true });
    await choose('e0');
    fireEvent.keyDown(drawing(), { key: 'ArrowRight' });
    fireEvent.keyDown(drawing(), { key: 'Delete' });
    expect(await elements()).toHaveProperty('length', 2);
    expect(screen.getByText('Choose a draft to change this object.')).toBeDefined();
    expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('false');
    expect(app.server.requests.filter((c) => c.method !== 'GET' && !c.url.pathname.includes('/auth/'))).toEqual([]);
    app.unmount();
  });

  it('SYN-U-070 while somebody else holds the lock the plan can only be looked at', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1', {
      routes: {
        'POST /api/v1/config/locks/{type}/{objectId}': () => problem(409, 'config.lock.held_by'),
        'GET /api/v1/config/locks/{type}/{objectId}': () => ({
          id: 'lock-9',
          ref: { type: planType, id: 'p1' },
          user: 'user-2',
          userName: 'Configurator One',
          acquiredAt: '2026-12-17T09:00:00Z',
          expiresAt: '2026-12-17T09:30:00Z',
        }),
      },
    });
    expect((await screen.findByTestId('lock-banner')).textContent).toContain('Configurator One');
    await choose('e0');
    fireEvent.keyDown(drawing(), { key: 'ArrowRight' });
    expect(status()).toBe('saved');
    expect(server.writes).toEqual([]);
    app.unmount();
  });

  it('SYN-U-250 without an answer that confirms the lock nothing is changed or written', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1', {
      routes: { 'POST /api/v1/config/locks/{type}/{objectId}': () => problem(503, 'common.unavailable') },
    });
    await choose('e0');
    await waitFor(() => expect(app.server.requests.some((r) => r.url.pathname.includes('/config/locks/'))).toBe(true));
    // The refusal has arrived: the page had time to open the plan for changes, and did not.
    await act(() => new Promise((later) => setTimeout(later, 100)));
    expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('false');
    fireEvent.keyDown(drawing(), { key: 'ArrowRight' });
    expect(status()).toBe('saved');
    expect(server.writes).toEqual([]);
    app.unmount();
  });

  it('SYN-U-238 work of somebody else is not written over: mine becomes a copy and theirs stays', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await nudge();
    const theirs = planContent('p1', [text(500)], 'Theirs');
    server.change('p1', theirs);
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    const question = await screen.findByTestId('plan-conflict');
    expect(server.writes).toEqual([]);
    fireEvent.click(within(question).getByRole('button', { name: 'Keep mine as a copy' }));
    expect(await screen.findByRole('heading', { name: /^Ground floor \(copy\)$/ })).toBeDefined();
    expect(server.writes).toHaveLength(1);
    expect(server.writes[0]?.id).not.toBe('p1');
    expect(xOf(server.writes[0]?.content)).toBe(11);
    expect(server.contents.get('p1')).toEqual(theirs);
    app.unmount();
  });

  it('SYN-U-239 leaving saves first', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await nudge();
    fireEvent.click(screen.getByRole('link', { name: 'Drafts' }));
    expect(await screen.findByRole('heading', { name: 'Drafts' })).toBeDefined();
    expect(server.writes.map((w) => xOf(w.content))).toEqual([11]);
    app.unmount();
  });

  it('SYN-U-240 leaving asks when saving fails; staying keeps the work, which is saved later', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await nudge();
    server.refuse = () => problem(503, 'common.unavailable');
    fireEvent.click(screen.getByRole('link', { name: 'Drafts' }));
    const question = await screen.findByRole('dialog', { name: 'Leave without saving?' });
    expect(status()).toBe('failed');
    fireEvent.click(within(question).getByRole('button', { name: 'Cancel' }));
    server.refuse = undefined;
    await save();
    expect(server.writes.map((w) => xOf(w.content))).toEqual([11]);
    app.unmount();
  });

  it('SYN-U-252 closing the window asks while something is unsaved, and saves it meanwhile', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    const close = () => {
      const closing = new Event('beforeunload', { cancelable: true });
      window.dispatchEvent(closing);
      return closing.defaultPrevented;
    };
    await editable();
    expect(close()).toBe(false);
    await nudge();
    expect(close()).toBe(true);
    await waitFor(() => expect(server.writes.map((w) => xOf(w.content))).toEqual([11]));
    await waitFor(() => expect(status()).toBe('saved'));
    // Everything is saved: it closes without a question.
    expect(close()).toBe(false);
    app.unmount();
  });

  it('SYN-U-262 groups, takes apart, duplicates and orders by key and by button, and says when it cannot', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const listed = async () => [...(await elements()).options].map((o) => o.textContent);
    const button = (name: RegExp) =>
      within(screen.getByRole('toolbar', { name: 'Arrange' })).getByRole('button', { name });
    const press = (key: string, more: object = {}) => fireEvent.keyDown(drawing(), { key, ctrlKey: true, ...more });
    expect(button(/^Group/)).toHaveProperty('disabled', true);
    await choose('e0', 'e1');
    fireEvent.click(button(/^Group/));
    expect(await listed()).toEqual(['Group']);
    press('G', { shiftKey: true });
    expect(await listed()).toEqual(['Text · Hall', 'Text · Stairs']);
    // Its parts are selected, to go on with them.
    expect(await chosen()).toEqual(['e0', 'e1']);
    await choose('e0');
    press('d');
    expect(await listed()).toEqual(['Text · Hall', 'Text · Stairs', 'Text · Hall']);
    expect([...(await elements()).options].findIndex((o) => o.selected)).toBe(2);
    fireEvent.click(button(/^To the back/));
    expect([...(await elements()).options].findIndex((o) => o.selected)).toBe(0);
    await choose('e0', 'e1');
    fireEvent.click(button(/^Align left/));
    await save();
    expect([0, 1, 2].map((i) => xOf(server.writes.at(-1)?.content, i))).toEqual([30, 10, 10]);
    fireEvent.click(button(/^Lock/));
    expect(button(/^Align left/)).toHaveProperty('disabled', true);
    // Nothing is taken out, so nothing is put on the clipboard.
    press('x');
    expect(await listed()).toHaveLength(3);
    expect(button(/^Paste/)).toHaveProperty('disabled', true);
    press('c');
    expect(button(/^Paste/)).toHaveProperty('disabled', false);
    fireEvent.click(button(/^Unlock/));
    expect(button(/^Align left/)).toHaveProperty('disabled', false);
    app.unmount();
  });

  it('SYN-U-270 grid and snapping are chosen by each person and kept', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const grid = () => screen.getByRole('checkbox', { name: 'Grid' });
    const size = () => screen.getByRole('textbox', { name: 'Grid size' });
    expect(grid()).toHaveProperty('checked', false);
    expect(screen.getByRole('checkbox', { name: 'Snap to elements' })).toHaveProperty('checked', true);
    fireEvent.click(grid());
    fireEvent.change(size(), { target: { value: '25' } });
    fireEvent.blur(size());
    // Not a size, or finer than a unit of the plan: what was there stays.
    for (const value of ['0', '0.5']) {
      fireEvent.change(size(), { target: { value } });
      fireEvent.blur(size());
      expect(size()).toHaveProperty('value', '25');
    }
    const kept = JSON.parse(app.storage.data.get('config.synoptics.aids.user-1') ?? '{}') as object;
    expect(kept).toEqual({ grid: true, size: 25, snap: true });
    // It is no part of the plan.
    expect(status()).toBe('saved');
    app.unmount();
    const again = await renderPlans(server, '/config/synoptics/p1', {
      storage: { 'config.synoptics.aids.user-1': JSON.stringify(kept) },
    });
    await editable();
    expect(grid()).toHaveProperty('checked', true);
    expect(size()).toHaveProperty('value', '25');
    again.unmount();
  });

  it('SYN-U-275 cuts what is free and leaves what is locked, on the plan and out of what is pasted', async () => {
    const server = planServer({
      p1: planContent('p1', [text(10), text(200, { text: { en: 'Stairs' }, locked: true })]),
    });
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const listed = async () => [...(await elements()).options].map((o) => o.textContent);
    await choose('e0', 'e1');
    // As an Arabic keyboard sends Ctrl+X and Ctrl+V.
    fireEvent.keyDown(drawing(), { key: 'ء', code: 'KeyX', ctrlKey: true });
    expect(await listed()).toEqual(['Text · Stairs']);
    fireEvent.keyDown(drawing(), { key: 'ر', code: 'KeyV', ctrlKey: true });
    expect(await listed()).toEqual(['Text · Stairs', 'Text · Hall']);
    app.unmount();
  });

  it('SYN-U-276 says what goes when a group with a name or a condition is taken apart, until the next change', async () => {
    const server = planServer({
      p1: planContent('p1', [
        text(10),
        { type: 'group', x: 0, y: 0, children: ['e0'], label: { en: 'Pumps' } },
        text(50),
        { type: 'group', x: 0, y: 0, children: ['e2'] },
      ]),
    });
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const said = () => screen.queryByText(/Undo brings (it|them) back/);
    const apart = () => fireEvent.click(screen.getByRole('button', { name: /^Take the group apart/ }));
    await choose('e3');
    apart();
    expect(said()).toBeNull();
    await choose('e1');
    apart();
    expect(said()?.closest('[role=status]')).not.toBeNull();
    await choose('e0');
    expect(said()).not.toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(said()).toBeNull();
    expect([...(await elements()).options].map((o) => o.textContent)).toContain('Group · Pumps');
    app.unmount();
  });

  it('SYN-U-059 puts a text by key, asks what it says, and adds nothing when that is given up', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const tool = (name: string) => screen.getByRole('button', { name });
    fireEvent.click(tool('Text'));
    expect(tool('Text').getAttribute('aria-pressed')).toBe('true');
    // The keys go to the drawing at once.
    expect(document.activeElement).toBe(drawing());
    fireEvent.keyDown(drawing(), { key: 'Enter' });
    fireEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    expect((await elements()).options).toHaveLength(2);
    fireEvent.click(tool('Text'));
    fireEvent.keyDown(drawing(), { key: 'Enter' });
    const dialog = screen.getByRole('dialog');
    const add = within(dialog).getByRole('button', { name: 'Add' });
    expect(add).toHaveProperty('disabled', true);
    fireEvent.change(within(dialog).getByLabelText('Text in English'), { target: { value: ' Lobby ' } });
    fireEvent.click(add);
    expect([...(await elements()).options].map((o) => o.textContent)).toContain('Text · Lobby');
    // It is selected, to be moved, and the tool is put away.
    expect(await chosen()).toHaveLength(1);
    expect(tool('Text').getAttribute('aria-pressed')).toBe('false');
    await save();
    const saved = server.writes.at(-1)?.content as { elements: object[] };
    expect(saved.elements[2]).toMatchObject({ type: 'text', layer: 'l', text: { en: 'Lobby' } });
    app.unmount();
  });

  it('SYN-U-291 undoing while corners are given takes the last one back, and changes nothing of the plan', async () => {
    const app = await renderPlans(planServer(site()), '/config/synoptics/p1');
    await nudge(2);
    const undo = () => fireEvent.keyDown(drawing(), { key: 'z', code: 'KeyZ', ctrlKey: true });
    const redo = () => fireEvent.keyDown(drawing(), { key: 'y', code: 'KeyY', ctrlKey: true });
    const x = () => within(screen.getByTestId('geometry')).getByLabelText<HTMLInputElement>('X').value;
    // One step to do again, which would take the place of what is drawn.
    undo();
    expect(x()).toBe('10');
    fireEvent.click(screen.getByRole('button', { name: 'Line with corners' }));
    click(100, 100);
    click(200, 100);
    click(200, 200);
    undo();
    redo();
    fireEvent.keyDown(drawing(), { key: 'Enter' });
    const added = await chosen();
    expect(added).toHaveLength(1);
    // Two corners on one line: it has no height.
    expect(within(screen.getByTestId('geometry')).queryByLabelText<HTMLInputElement>('Height')?.value ?? '0').toBe('0');
    // With nothing begun it undoes as ever.
    undo();
    expect((await elements()).options).toHaveLength(2);
    app.unmount();
  });

  it('SYN-U-298 the buttons for undo and redo do what the keys do while corners are given', async () => {
    const app = await renderPlans(planServer(site()), '/config/synoptics/p1');
    await editable();
    const button = (name: string) => screen.getByRole<HTMLButtonElement>('button', { name });
    const off = () => [button('Undo').disabled, button('Redo').disabled];
    expect(off()).toEqual([true, true]);
    fireEvent.click(button('Line with corners'));
    expect(off()).toEqual([true, true]);
    click(100, 100);
    click(200, 100);
    expect(off()).toEqual([false, true]);
    fireEvent.click(button('Undo'));
    expect(off()).toEqual([false, true]);
    // The last corner is gone: nothing is drawn any more.
    fireEvent.click(button('Undo'));
    expect(off()).toEqual([true, true]);
    // A step to do again is not offered while something is drawn, and is there afterwards.
    await nudge();
    fireEvent.click(button('Undo'));
    expect(off()).toEqual([true, false]);
    fireEvent.click(button('Line with corners'));
    click(100, 100);
    expect(off()).toEqual([false, true]);
    fireEvent.keyDown(drawing(), { key: 'Escape' });
    expect(off()).toEqual([true, false]);
    app.unmount();
  });

  it('SYN-U-288 a text that was begun is kept while the lock is lost, not dropped by adding it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let held = true;
      const app = await renderPlans(planServer(site()), '/config/synoptics/p1', {
        routes: {
          'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) =>
            held
              ? { id: 'lock-1', ref: { type: planType, id: 'p1' }, user: 'user-1', userName: 'Me' }
              : params['objectId'] === 'renew'
                ? problem(404, 'config.lock.not_found')
                : problem(503, 'common.unavailable'),
        },
      });
      await editable();
      fireEvent.click(screen.getByRole('button', { name: 'Text' }));
      fireEvent.keyDown(drawing(), { key: 'Enter' });
      const dialog = screen.getByRole('dialog');
      const field = within(dialog).getByLabelText('Text in English');
      fireEvent.change(field, { target: { value: 'Lobby' } });
      const add = within(dialog).getByRole('button', { name: 'Add' });
      expect(add).toHaveProperty('disabled', false);
      held = false;
      await act(() => vi.advanceTimersByTimeAsync(lockRenewMs));
      await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('false'));
      expect(add).toHaveProperty('disabled', true);
      expect(field).toHaveProperty('value', 'Lobby');
      app.unmount();
    } finally {
      vi.useRealTimers();
    }
  });

  it('SYN-U-286 draws a shape by key, undoes it, and Escape puts the tool away; without a free layer there is none', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    const tool = (name: string) => screen.getByRole('button', { name });
    await choose('e0');
    fireEvent.click(tool('Rectangle'));
    // What was selected is not in the way of what is drawn.
    expect(await chosen()).toEqual([]);
    fireEvent.keyDown(drawing(), { key: 'Escape' });
    expect(tool('Rectangle').getAttribute('aria-pressed')).toBe('false');
    fireEvent.keyDown(drawing(), { key: 'Enter' });
    expect((await elements()).options).toHaveLength(2);
    fireEvent.click(tool('Rectangle'));
    fireEvent.keyDown(drawing(), { key: 'Enter' });
    expect((await elements()).options).toHaveLength(3);
    fireEvent.keyDown(drawing(), { key: 'z', code: 'KeyZ', ctrlKey: true });
    expect((await elements()).options).toHaveLength(2);
    app.unmount();

    const locked = { ...planContent('p1', [text(10)]), layers: [{ id: 'l', name: {}, locked: true }] };
    const other = await renderPlans(planServer({ p1: locked }), '/config/synoptics/p1');
    await editable();
    expect(tool('Rectangle')).toHaveProperty('disabled', true);
    other.unmount();
  });

  it('SYN-U-263 what is copied in one plan is pasted into another one, with what it is bound to', async () => {
    const server = planServer({
      p1: planContent('p1', [{ type: 'device', device: 'd1', x: 5, y: 5 }]),
      p2: planContent('p2', [], 'Roof'),
    });
    const app = await renderPlans(server, '/config/synoptics/p1');
    await editable();
    expect(screen.getByRole('button', { name: /^Paste/ })).toHaveProperty('disabled', true);
    await choose('e0');
    fireEvent.keyDown(drawing(), { key: 'c', ctrlKey: true });
    fireEvent.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Plans' }));
    fireEvent.click(await screen.findByRole('link', { name: /Roof/ }));
    await screen.findByRole('heading', { name: 'Roof' });
    await editable();
    fireEvent.keyDown(drawing(), { key: 'v', ctrlKey: true });
    await save();
    const [pasted] = (server.writes.at(-1)?.content as { elements: { id: string }[] }).elements;
    expect(server.writes.at(-1)?.id).toBe('p2');
    expect(pasted).toMatchObject({ type: 'device', device: 'd1', x: 5, y: 5, layer: 'l' });
    expect(pasted?.id).not.toBe('e0');
    app.unmount();
  });

  it('SYN-U-241 publishing saves the last changes first, and does not begin when that fails', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1');
    await nudge();
    server.refuse = () => problem(503, 'common.unavailable');
    const publish = within(screen.getByTestId('draft-bar')).getByRole('button', { name: 'Publish…' });
    fireEvent.click(publish);
    await waitFor(() => expect(status()).toBe('failed'));
    expect(screen.queryByTestId('publish-dialog')).toBeNull();
    server.refuse = undefined;
    fireEvent.click(publish);
    expect(await screen.findByTestId('publish-dialog')).toBeDefined();
    expect(server.writes.map((w) => xOf(w.content))).toEqual([11]);
    app.unmount();
  });

  it('SYN-U-242 a draft that is closed elsewhere takes no work with it: it is saved in the next draft', async () => {
    const server = planServer(site());
    const app = await renderPlans(server, '/config/synoptics/p1', {
      routes: {
        'GET /api/v1/drafts': () => ({ items: [summaryOf(draftOf({ id: 'd2', version: 1 }))] }),
      },
    });
    await nudge();
    await waitFor(() => expect(app.live.subscriptions.has('drafts')).toBe(true));
    act(() => app.live.emitDelta('drafts', { ...summaryOf(server.draft), status: 'published', version: 9 }, 1));
    expect(await screen.findByText(/^The draft is closed/)).toBeDefined();
    server.draft = draftOf({ id: 'd2', version: 1 });
    fireEvent.change(screen.getByLabelText('Active draft'), { target: { value: 'd2' } });
    await waitFor(() => expect(server.writes.map((w) => xOf(w.content))).toEqual([11]));
    await waitFor(() => expect(status()).toBe('saved'));
    app.unmount();
  });

  it('SYN-U-243 a problem leads to its element, also when elements before it are gone since', async () => {
    const draft = draftOf({
      problems: [
        {
          severity: 'error',
          code: 'synoptics.binding.device_missing',
          args: {},
          object: { type: planType, id: 'p1' },
          path: '/elements/1/device',
          fixes: [],
        },
      ],
      errors: 1,
    });
    const app = await renderPlans(planServer(site(), draft), '/config/synoptics/p1');
    await editable();
    await choose('e0');
    fireEvent.keyDown(drawing(), { key: 'Delete' });
    fireEvent.click(within(screen.getByTestId('plan-problems')).getByRole('button'));
    expect(await chosen()).toEqual(['e1']);
    app.unmount();
  });

  it('SYN-U-244 every control has a name, in a language written from right to left too, and the plan is not mirrored', async () => {
    const app = await renderPlans(planServer(site()), '/config/synoptics/p1', {
      culture: 'ar',
      permissions: planPermissions,
    });
    await waitFor(() => expect(screen.getByTestId('plan-editor').querySelector('select')?.options.length).toBe(2));
    const found = await axe.run(screen.getByTestId('plan-editor'), { rules: { 'color-contrast': { enabled: false } } });
    expect(found.violations.map((v) => v.id)).toEqual([]);
    expect(drawing().getAttribute('dir')).toBe('ltr');
    // SYN-U-249: written as in the viewer, in the direction of the language.
    const texts = Konva.stages.at(-1)?.find('Text') ?? [];
    expect(texts.map((written) => written.getAttr('direction') as string)).toEqual(['rtl', 'rtl']);
    app.unmount();
  });
});
