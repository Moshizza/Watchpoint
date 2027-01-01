import 'vitest-canvas-mock';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import axe from 'axe-core';
import { describe, expect, it } from 'vitest';
import { MonacoContext } from '../alarms/CelEditor.tsx';
import { cameraType, fakeMonaco } from '../test-support/alarms.tsx';
import { device } from '../test-support/registry.tsx';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';

const open = async (element: object) => {
  const server = planServer({ p1: planContent('p1', [element]) });
  const monaco = fakeMonaco();
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes: {
      'GET /api/v1/devices/{id}': () => device('d1', 'Door 1'),
      'GET /api/v1/types/{id}/versions/{version}': () => cameraType,
    },
    extensions: [
      {
        id: 'fake-monaco',
        provider: (children) => <MonacoContext.Provider value={monaco.load}>{children}</MonacoContext.Provider>,
      },
    ],
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  const list = screen.getByRole<HTMLSelectElement>('listbox', { name: /^Elements/ });
  [...list.options].forEach((option) => {
    option.selected = option.value === 'e0';
  });
  fireEvent.change(list);
  return {
    app,
    monaco,
    async saved() {
      fireEvent.click(screen.getByRole('button', { name: 'Save' }));
      await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
      return (server.writes.at(-1)?.content as { elements: Record<string, unknown>[] }).elements[0];
    },
  };
};
const panel = () => within(screen.getByTestId('rules'));
const dialog = () => within(screen.getByRole('dialog'));
const start = async (name: string) => {
  const button = panel().getByRole('button', { name });
  await waitFor(() => expect(button).toHaveProperty('disabled', false));
  fireEvent.click(button);
  return dialog();
};
const pick = (label: string, value: string) => fireEvent.change(dialog().getByLabelText(label), { target: { value } });
const done = () => fireEvent.click(dialog().getByRole('button', { name: 'Apply' }));
const state = (more: object = {}) => ({
  id: 'd1',
  displayName: 'Door 1',
  typeId: 'acme.camera',
  typeVersion: '1',
  overall: 'alarm',
  serverUnavailable: false,
  health: { connectivity: 'online', faults: [] },
  properties: { 'occupancy.count': { value: { k: 'int', v: 7 }, quality: 'good' } },
  ...more,
});

describe('the rules beside the drawing', () => {
  it('SYN-U-332 makes a rule from a state, orders and removes rules, each as one step', async () => {
    const { app, saved } = await open({
      type: 'device',
      device: 'd1',
      appearance: [{ when: { state: ['offline'] }, badge: 'off' }],
    });
    const form = await start('New rule…');
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);
    const apply = form.getByRole('button', { name: 'Apply' });
    // A condition alone does nothing.
    expect(apply).toHaveProperty('disabled', true);
    expect(form.getByText(/Choose what changes/)).toBeDefined();
    fireEvent.click(form.getByRole('checkbox', { name: 'Fault' }));
    fireEvent.click(form.getByRole('checkbox', { name: 'Blink' }));
    pick('Fill', 'state');
    done();
    const added = { when: { state: ['alarm', 'fault'] }, fill: 'state', blink: true };
    expect((await saved())?.['appearance']).toEqual([{ when: { state: ['offline'] }, badge: 'off' }, added]);
    fireEvent.click(panel().getByRole('button', { name: 'Rule 2 first' }));
    expect(((await saved())?.['appearance'] as unknown[])[0]).toEqual(added);
    fireEvent.click(panel().getByRole('button', { name: 'Remove rule 2' }));
    fireEvent.click(panel().getByRole('button', { name: 'Remove rule 1' }));
    expect(await saved()).not.toHaveProperty('appearance');
    fireEvent.click(screen.getByRole('button', { name: 'Undo' }));
    expect(await saved()).toHaveProperty('appearance');
    app.unmount();
  });

  it('SYN-U-386 calls every state by its name', async () => {
    const { app } = await open({ type: 'device', device: 'd1' });
    const form = await start('New rule…');
    const names = within(form.getByRole('group', { name: 'In one of these states' }))
      .getAllByRole('checkbox')
      .map((box) => box.closest('label')?.textContent);
    expect(names.toSorted()).toEqual([
      'Active',
      'Alarm',
      'Disabled',
      'Fault',
      'Maintenance',
      'Normal',
      'Offline',
      'Unknown',
      'Warning',
    ]);
    app.unmount();
  });

  it('SYN-U-333 builds a condition from the properties the device has, and says whether it holds now', async () => {
    const { app, saved } = await open({ type: 'device', device: 'd1' });
    await start('New rule…');
    pick('Condition', 'property');
    const names = [...dialog().getByLabelText<HTMLSelectElement>('Property').options].map((o) => o.value);
    expect(names).toEqual(['lock.locked', 'doorPosition.position', 'occupancy.count']);
    pick('Property', 'occupancy.count');
    pick('Comparison', 'gt');
    pick('Value', 'many');
    expect(dialog().getByLabelText('Value').getAttribute('aria-invalid')).toBe('true');
    expect(dialog().getByText('Write a number.')).toBeDefined();
    pick('Value', '5');
    expect(dialog().queryByText('Write a number.')).toBeNull();
    // Nothing is known of the device yet: that is not "no".
    expect(dialog().getByTestId('rule-now').textContent).toContain('cannot be said');
    await waitFor(() => expect(app.live.subscriptions.has('devices')).toBe(true));
    act(() => app.live.emitSnapshot('devices', [state()], 1));
    await waitFor(() => expect(dialog().getByTestId('rule-now').textContent).toContain('holds now'));
    pick('Value', '9');
    expect(dialog().getByTestId('rule-now').textContent).toContain('does not hold now');
    pick('Hidden or shown', 'false');
    done();
    expect((await saved())?.['appearance']).toEqual([
      { when: { property: 'occupancy.count', gt: 9 }, visibility: false },
    ]);
    app.unmount();
  });

  it('SYN-U-082 checks an expression as it is written, with its result for the device, and takes none that is wrong', async () => {
    const { app, monaco, saved } = await open({ type: 'device', device: 'd1' });
    await waitFor(() => expect(app.live.subscriptions.has('devices')).toBe(true));
    act(() => app.live.emitSnapshot('devices', [state()], 1));
    await start('New rule…');
    pick('Condition', 'expression');
    pick('Badge', 'full');
    await waitFor(() => expect(monaco.editors).toHaveLength(1));
    const write = (text: string) => {
      const area = monaco.editors[0]?.textarea as HTMLTextAreaElement;
      fireEvent.input(area, { target: { value: text } });
    };
    const apply = () => dialog().getByRole('button', { name: 'Apply' });
    for (const wrong of ['device.occupancy.count >', 'device.occupancy.count + 1', "'x' in device.tags"]) {
      write(wrong);
      await waitFor(() =>
        expect(within(dialog().getByTestId('cel-problems')).getAllByRole('listitem')).not.toHaveLength(0),
      );
      expect(apply(), wrong).toHaveProperty('disabled', true);
    }
    write('device.occupancy.count > 6');
    // Escape closes the suggestions of the editor, not the dialog with all that was written.
    fireEvent.keyDown(monaco.editors[0]?.textarea as HTMLElement, { key: 'Escape' });
    await waitFor(() => expect(dialog().getByTestId('rule-now').textContent).toContain('holds now'));
    fireEvent.click(apply());
    expect((await saved())?.['appearance']).toEqual([
      { when: { expression: 'device.occupancy.count > 6' }, badge: 'full' },
    ]);
    app.unmount();
  });

  it('SYN-U-337 several values are written as they are typed, spaces in them too, and trimmed when the rule is made', async () => {
    const when = { property: 'info.text', in: ['Hall', 'Yard'] };
    const { app, saved } = await open({ type: 'device', device: 'd1', appearance: [{ when, badge: 'x' }] });
    await start('Change rule 1…');
    const field = () => dialog().getByLabelText<HTMLInputElement>('Value');
    expect(field().value).toBe('Hall; Yard');
    // Key by key: what stands there is what was typed.
    for (const text of ['Hall ', 'Hall n', 'Hall north;', 'Hall north; ', 'Hall north; Yard', 'Hall north; Yard; ']) {
      pick('Value', text);
      expect(field().value).toBe(text);
    }
    done();
    expect((await saved())?.['appearance']).toEqual([{ when: { ...when, in: ['Hall north', 'Yard'] }, badge: 'x' }]);
    app.unmount();
  });

  it('SYN-U-354 the expression editor has the colours of the page, also when they change', async () => {
    const root = document.documentElement;
    root.dataset['theme'] = 'dark';
    const { app, monaco } = await open({ type: 'device', device: 'd1' });
    await start('New rule…');
    pick('Condition', 'expression');
    await waitFor(() => expect(monaco.editors).toHaveLength(1));
    expect(monaco.editors[0]?.theme).toBe('vs-dark');
    for (const [theme, name] of [
      ['light', 'vs'],
      ['high-contrast', 'hc-black'],
    ] as const) {
      root.dataset['theme'] = theme;
      await waitFor(() => expect(monaco.themes.at(-1)).toBe(name));
    }
    app.unmount();
    delete root.dataset['theme'];
  });

  it('SYN-U-334 sets when an element is shown, and offers nothing where nothing could change', async () => {
    const { app, saved } = await open({
      type: 'zone',
      points: [
        [0, 0],
        [9, 0],
        [9, 9],
      ],
    });
    const form = await start('Shown only when…');
    // A zone has a state and no properties.
    expect([...form.getByLabelText<HTMLSelectElement>('Condition').options].map((o) => o.value)).toEqual(['state']);
    expect(form.queryByLabelText('Badge')).toBeNull();
    done();
    expect((await saved())?.['visibleWhen']).toEqual({ state: ['alarm'] });
    fireEvent.click(panel().getByRole('button', { name: 'Always shown' }));
    expect(await saved()).not.toHaveProperty('visibleWhen');
    app.unmount();
    const { app: other } = await open({ type: 'shape', shape: 'rect' });
    expect(screen.queryByTestId('rules')).toBeNull();
    other.unmount();
  });
});
