import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderAlarms, rule } from './test-support/alarms.tsx';
import { draftOf } from './test-support/fixtures.tsx';
import type { StoredEntry } from './test-support/registry.tsx';

type Harness = Awaited<ReturnType<typeof renderAlarms>>;

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;
const save = () => within(screen.getByTestId('object-editor')).getByRole('button', { name: 'Save' });
const lastEntry = (h: Harness) => h.stored.at(-1) as StoredEntry & { content: Record<string, unknown> };
const previews = (h: Harness) =>
  h.server.requests.filter((r) => r.method === 'POST' && r.url.pathname === '/api/v1/alarm-rules/scope-preview');

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('alarm rules list', () => {
  it('UIF-U-071 rules list shows translated trigger and scope summaries', async () => {
    await renderAlarms({ initialEntries: ['/config/alarm-rules'], draft: draftOf() });
    const table = await screen.findByTestId('rules-table');
    const unlocked = await within(table).findByTestId('rule-r1');
    await waitFor(() => {
      expect(plain(within(unlocked).getByTestId('rule-trigger').textContent)).toMatch(/^When /);
    });
    expect(plain(within(unlocked).getByTestId('rule-scope').textContent)).toBe('types acme.camera');
    expect(plain(within(unlocked).getByTestId('rule-overrides').textContent)).toBe('2');
    const forced = within(table).getByTestId('rule-r2');
    expect(plain(within(forced).getByTestId('rule-trigger').textContent)).toMatch(/^On /);
    expect(plain(within(forced).getByTestId('rule-scope').textContent)).toBe('in Campus › Building A');
    const offline = within(table).getByTestId('rule-r3');
    expect(plain(within(offline).getByTestId('rule-trigger').textContent)).toBe('When offline or no fault');
    expect(plain(within(offline).getByTestId('rule-scope').textContent)).toBe('categories Video');
    expectNoUntranslatedText(table);

    const user = userEvent.setup();
    await user.selectOptions(screen.getByRole('combobox', { name: 'Enabled' }), 'off');
    expect(within(table).queryByTestId('rule-r1')).toBeNull();
    expect(within(table).getByTestId('rule-r2')).toBeTruthy();
    await user.selectOptions(screen.getByRole('combobox', { name: 'Enabled' }), 'all');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Trigger kind' }), 'health');
    expect(within(table).getAllByRole('row')).toHaveLength(2);
    await user.selectOptions(screen.getByRole('combobox', { name: 'Trigger kind' }), 'all');
    await user.type(screen.getByRole('textbox', { name: 'Search rules' }), 'door');
    expect(within(table).queryByTestId('rule-r3')).toBeNull();
    expect(within(table).getByTestId('rule-r1')).toBeTruthy();
  });

  it('UIF-U-072 duplicate creates a draft entry with a new key and name, then opens it', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules'],
      draft: draftOf(),
      rules: [rule('r1', 'Door unlocked', { templateKey: 'tpl.door' }), rule('r9', 'Copy taken', { key: 'rule.r1.copy' })],
    });
    const row = await screen.findByTestId('rule-r1');
    await userEvent.setup().click(within(row).getByRole('button', { name: 'Duplicate' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    const sent = lastEntry(h);
    expect(sent.operation).toBe('create');
    expect(sent.ref.type).toBe('alarms.rule');
    expect(sent.ref.id).not.toBe('r1');
    expect(sent.content['key']).toBe('rule.r1.copy2');
    expect(sent.content['name']).toEqual({ default: 'Door unlocked (copy)', translations: {} });
    expect(sent.content).not.toHaveProperty('templateKey');
    expect(sent.content['trigger']).toEqual(rule('r1', '').trigger);
    expect(await screen.findByTestId('object-editor')).toBeTruthy();
  });
});

describe('alarm rule editor', () => {
  it('UIF-U-073 general fields: key, name, priority with the bands from the settings', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const general = await screen.findByTestId('rule-general');
    await within(general).findByDisplayValue('Door unlocked');
    const band = within(general).getByTestId('priority-band');
    expect(band.textContent).toBe('High');
    const number = within(general).getByRole('spinbutton', { name: 'Priority value' });
    fireEvent.change(number, { target: { value: '40' } });
    expect(band.textContent).toBe('Critical');
    const slider = within(general).getByRole('slider', { name: 'Priority' });
    expect(plain(slider.getAttribute('aria-valuetext'))).toBe('40 (Critical)');
    fireEvent.change(slider, { target: { value: '950' } });
    expect(band.textContent).toBe('Information');

    const user = userEvent.setup();
    const key = within(general).getByRole('textbox', { name: 'Key' });
    await user.clear(key);
    await user.type(key, 'Bad key');
    await waitFor(() => {
      expect(document.getElementById('field-key-problems')?.textContent).toBe('The value has the wrong format.');
    });
    await user.clear(key);
    await user.type(key, 'door.unlocked');
    await user.click(within(general).getByRole('checkbox', { name: 'Enabled' }));
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    const sent = lastEntry(h);
    expect(sent.operation).toBe('update');
    expect(sent.content['key']).toBe('door.unlocked');
    expect(sent.content['priority']).toBe(950);
    expect(sent.content['enabled']).toBe(false);
    expectNoUntranslatedText(general);
  });

  it('UIF-U-074 scope builder shows the live device count and a sample', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const scope = await screen.findByTestId('rule-scope');
    const count = within(scope).getByTestId('scope-count');
    await waitFor(() => {
      expect(plain(count.textContent)).toBe('3 matching devices');
    });
    const before = previews(h).length;
    const user = userEvent.setup();
    const tags = within(scope).getByTestId('scope-tags-any');
    await user.click(within(tags).getByRole('checkbox', { name: 'Camera' }));
    await waitFor(() => {
      expect(plain(count.textContent)).toBe('2 matching devices');
    });
    expect(previews(h).length).toBeGreaterThan(before);
    expect(previews(h).at(-1)?.body).toMatchObject({ types: ['acme.camera'], tagsAny: ['t-cam'] });
    const sample = within(scope).getByTestId('scope-sample');
    expect(within(sample).getByText('Camera 1')).toBeTruthy();
    expect(within(sample).getByText('Camera 3')).toBeTruthy();
    expect(within(sample).queryByText('Door 2')).toBeNull();
    expectNoUntranslatedText(scope);
  });

  it('UIF-U-075 trigger builder generates the CEL condition', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const trigger = await screen.findByTestId('rule-trigger');
    const generated = await within(trigger).findByTestId('generated-cel');
    expect(generated.textContent).toBe('device.lock.locked == false');
    expect(generated.getAttribute('dir')).toBe('ltr');
    const user = userEvent.setup();
    await within(trigger).findByRole('option', { name: 'occupancy.count' });
    await user.click(within(trigger).getByRole('button', { name: 'Add condition' }));
    const property = within(trigger).getByRole('combobox', { name: 'Property of row 2' });
    await user.selectOptions(property, 'occupancy.count');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Operator of row 2' }), '>');
    await user.type(within(trigger).getByRole('textbox', { name: 'Value of row 2' }), '3');
    expect(generated.textContent).toBe('device.lock.locked == false && device.occupancy.count > 3');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Combine rows' }), '||');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Property of row 1' }), 'doorPosition.position');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Value of row 1' }), 'open');
    expect(generated.textContent).toBe('device.doorPosition.position == "open" || device.occupancy.count > 3');
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['trigger']).toEqual({
      type: 'state',
      condition: 'device.doorPosition.position == "open" || device.occupancy.count > 3',
    });
    expectNoUntranslatedText(trigger);
  });

  it('UIF-U-076 advanced switch keeps the expression; back to the builder only when representable', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const trigger = await screen.findByTestId('trigger-editor');
    const user = userEvent.setup();
    const advanced = within(trigger).getByRole('switch', { name: 'Advanced (CEL)' });
    await user.click(advanced);
    const code = await within(trigger).findByRole('textbox', { name: 'Condition' });
    expect((code as HTMLTextAreaElement).value).toBe('device.lock.locked == false');
    expect(h.monaco.editors).toHaveLength(2);

    fireEvent.input(code, { target: { value: 'device.lock.locked == false && (device.occupancy.count + 1) > 3' } });
    await waitFor(() => {
      expect(within(trigger).getByTestId('not-representable')).toBeTruthy();
    });
    expect((advanced as HTMLInputElement).disabled).toBe(true);

    fireEvent.input(code, { target: { value: 'device.occupancy.count >= 2' } });
    await waitFor(() => {
      expect((advanced as HTMLInputElement).disabled).toBe(false);
    });
    expect(within(trigger).queryByTestId('not-representable')).toBeNull();
    await user.click(advanced);
    const builder = within(trigger).getByTestId('condition-builder');
    expect((within(builder).getByRole('combobox', { name: 'Property of row 1' }) as HTMLSelectElement).value).toBe(
      'occupancy.count',
    );
    expect((within(builder).getByRole('combobox', { name: 'Operator of row 1' }) as HTMLSelectElement).value).toBe('>=');
    expect((within(builder).getByRole('textbox', { name: 'Value of row 1' }) as HTMLInputElement).value).toBe('2');
    expect(within(trigger).getByTestId('generated-cel').textContent).toBe('device.occupancy.count >= 2');
  });

  it('UIF-U-077 CEL editor registers tokens, completion and hover from the expression services', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      rules: [rule('r1', 'Door unlocked', { condition: 'device.' })],
    });
    const extra = await screen.findByTestId('extra-condition');
    const code = await within(extra).findByRole('textbox', { name: 'Extra condition' });
    expect(code.dataset['language']).toBe('wp-cel');
    expect(code.closest('[dir]')?.getAttribute('dir')).toBe('ltr');
    expect(h.monaco.languages).toEqual(['wp-cel']);
    const tokens = h.monaco.tokens.get('wp-cel') as { keywords: string[] };
    expect(tokens.keywords).toEqual(expect.arrayContaining(['true', 'false', 'null', 'in']));

    const editor = h.monaco.editors.find((candidate) => candidate.textarea === code);
    const model = editor?.getModel();
    expect(model).toBeDefined();
    await waitFor(() => {
      const items = h.monaco.completion
        .get('wp-cel')
        ?.provideCompletionItems(model!, { lineNumber: 1, column: 8 })
        .suggestions.map((item) => (item as { label: string }).label);
      expect(items).toEqual(expect.arrayContaining(['lock', 'doorPosition', 'occupancy']));
    });
    fireEvent.input(code, { target: { value: 'device.lock.locked' } });
    const hover = h.monaco.hover.get('wp-cel')?.provideHover(model!, { lineNumber: 1, column: 15 }) as {
      contents: { value: string }[];
    } | null;
    expect(hover?.contents[0]?.value).toBe('**locked** · true/false');
  });

  it('UIF-U-078 type-check problems become editor markers and a translated list', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const extra = await screen.findByTestId('extra-condition');
    const code = await within(extra).findByRole('textbox', { name: 'Extra condition' });
    await waitFor(() => {
      expect(h.monaco.editors.some((editor) => editor.textarea === code)).toBe(true);
    });
    fireEvent.input(code, { target: { value: 'device.lock.locked == 3' } });
    const problems = within(extra).getByTestId('cel-problems');
    await waitFor(() => {
      expect(problems.children.length).toBeGreaterThan(0);
    });
    const model = h.monaco.editors.find((editor) => editor.textarea === code)!.getModel();
    await waitFor(() => {
      expect(h.monaco.markers.get(model)?.length).toBeGreaterThan(0);
    });
    const marker = h.monaco.markers.get(model)![0]!;
    expect(marker.severity).toBe(8);
    expect(marker.startLineNumber).toBe(1);
    expect(marker.message).toBe(plain(problems.children[0]?.textContent));
    expectNoUntranslatedText(problems);

    fireEvent.input(code, { target: { value: 'device.lock.locked == true' } });
    await waitFor(() => {
      expect(h.monaco.markers.get(model)).toEqual([]);
    });
    expect(problems.children).toHaveLength(0);
  });

  it('UIF-U-079 test against device evaluates the expression on the server', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const trigger = await screen.findByTestId('trigger-editor');
    const user = userEvent.setup();
    await user.click(within(trigger).getByRole('switch', { name: 'Advanced (CEL)' }));
    const panel = await within(trigger).findByTestId('cel-test');
    const device = within(panel).getByRole('combobox', { name: 'Test against device' });
    await within(device).findByRole('option', { name: 'Camera 1' });
    await user.selectOptions(device, 'd1');
    await user.click(within(panel).getByRole('button', { name: 'Test' }));
    const result = await within(panel).findByTestId('cel-test-result');
    expect(plain(result.textContent)).toBe('Result: true (bool)');
    const sent = h.server.requests.find((r) => r.url.pathname === '/api/v1/alarm-rules/test-condition');
    expect(sent?.body).toEqual({ expression: 'device.lock.locked == false', deviceId: 'd1' });
  });

  it('UIF-U-080 lifecycle validation: delays at most 24 h, optional maximum shelve, server problems inline', async () => {
    const puts: StoredEntry[] = [];
    await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      routes: {
        'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
          const sent = body as StoredEntry;
          puts.push(sent);
          const problem = {
            severity: 'error',
            code: 'alarms.rule.delay_range',
            args: {},
            object: sent.ref,
            path: '/lifecycle/maxShelve',
            fixes: [],
          };
          return { draft: draftOf({ version: 5, problems: [problem], errors: 1 }), entry: null, problems: [problem] };
        },
      },
    });
    const lifecycle = await screen.findByTestId('lifecycle');
    await within(screen.getByTestId('rule-general')).findByDisplayValue('Door unlocked');
    const user = userEvent.setup();
    const start = within(lifecycle).getByRole('spinbutton', { name: 'Start delay' });
    await user.selectOptions(within(lifecycle).getByRole('combobox', { name: named('Unit of Start delay') }), 'hours');
    await user.clear(start);
    await user.type(start, '25');
    expect(await within(lifecycle).findByText((content) => plain(content) === 'At most 24 hours.')).toBeTruthy();
    expect(start.getAttribute('aria-invalid')).toBe('true');
    await user.clear(start);
    await user.type(start, '2');
    expect(within(lifecycle).queryByText((content) => plain(content) === 'At most 24 hours.')).toBeNull();

    const shelve = within(lifecycle).getByRole('spinbutton', { name: 'Maximum shelve time' });
    expect((shelve as HTMLInputElement).value).toBe('');
    await user.selectOptions(within(lifecycle).getByRole('combobox', { name: named('Unit of Maximum shelve time') }), 'hours');
    await user.type(shelve, '8');
    await user.click(within(lifecycle).getByRole('checkbox', { name: 'Report required' }));
    await user.selectOptions(within(lifecycle).getByRole('combobox', { name: 'When it happens again' }), 'newAlarm');
    await user.click(save());
    await waitFor(() => {
      expect(puts).toHaveLength(1);
    });
    const sent = puts[0]?.content as Record<string, unknown>;
    expect(sent['startDelay']).toBe('PT2H');
    expect(sent['lifecycle']).toMatchObject({ maxShelve: 'PT8H', reportRequired: true, repeat: 'newAlarm' });
    await waitFor(() => {
      expect(within(lifecycle).getByText('The delay is out of range.')).toBeTruthy();
    });
    expectNoUntranslatedText(lifecycle);
  });

  it('UIF-U-081 escalation steps must grow in delay; out-of-order steps are flagged and can be sorted', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      rules: [
        rule('r1', 'Door unlocked', {
          escalation: [
            { after: 'PT5M', when: 'notAcknowledged', notifyGroups: [], louderSound: false },
            { after: 'PT10M', when: 'notResolved', notifyGroups: ['g1'], louderSound: true, raisePriorityTo: 20 },
          ],
        }),
      ],
    });
    const escalation = await screen.findByTestId('escalation');
    await within(escalation).findByTestId('escalation-step-1');
    expect(within(escalation).queryByTestId('escalation-order')).toBeNull();
    const user = userEvent.setup();
    await user.click(within(within(escalation).getByTestId('escalation-step-1')).getByRole('button', { name: 'Move up' }));
    const alert = await within(escalation).findByRole('alert');
    expect(alert.textContent).toContain('Steps are not in increasing order of delay.');
    expect(within(escalation).getByTestId('escalation-step-1').dataset['outOfOrder']).toBe('true');
    await user.click(within(alert).getByRole('button', { name: 'Sort by delay' }));
    expect(within(escalation).queryByRole('alert')).toBeNull();

    await user.click(within(escalation).getByRole('button', { name: 'Add step' }));
    const third = within(escalation).getByTestId('escalation-step-2');
    const after = within(third).getByRole('spinbutton', { name: 'Step 3 after' });
    await user.selectOptions(within(third).getByRole('combobox', { name: named('Unit of Step 3 after') }), 'minutes');
    await user.clear(after);
    await user.type(after, '30');
    await user.click(within(third).getByRole('checkbox', { name: 'Managers' }));
    expect(within(escalation).queryByRole('alert')).toBeNull();
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    const steps = lastEntry(h).content['escalation'] as { after: string; notifyGroups: string[] }[];
    expect(steps.map((step) => step.after)).toEqual(['PT5M', 'PT10M', 'PT30M']);
    expect(steps[2]?.notifyGroups).toEqual(['g2']);
    expectNoUntranslatedText(escalation);
  });

  it('UIF-U-082 action forms per kind build the ALM parameters', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const actions = await screen.findByTestId('actions');
    await within(screen.getByTestId('rule-general')).findByDisplayValue('Door unlocked');
    const user = userEvent.setup();
    await user.click(within(actions).getByRole('button', { name: 'Add action' }));
    const first = within(actions).getByTestId('action-0');
    await user.click(within(within(first).getByTestId('action-0-groups')).getByRole('checkbox', { name: 'Guards' }));

    await user.click(within(actions).getByRole('button', { name: 'Add action' }));
    let second = within(actions).getByTestId('action-1');
    await user.selectOptions(within(second).getByRole('combobox', { name: 'Kind' }), 'command');
    second = within(actions).getByTestId('action-1');
    const form = within(second).getByTestId('action-1-form');
    expect(within(form).getByRole('option', { name: "The alarm's device" })).toBeTruthy();
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Target' }), 'device');
    await user.type(within(form).getByRole('textbox', { name: 'Device' }), 'd3');
    await user.type(within(form).getByRole('textbox', { name: /^Command/ }), 'lock.lock');
    await user.selectOptions(within(second).getByRole('combobox', { name: 'On' }), 'acknowledged');

    await user.click(within(actions).getByRole('button', { name: 'Add action' }));
    const third = within(actions).getByTestId('action-2');
    await user.selectOptions(within(third).getByRole('combobox', { name: 'Kind' }), 'notify');
    const notify = within(within(actions).getByTestId('action-2')).getByTestId('action-2-form');
    await user.type(within(notify).getByRole('textbox', { name: 'Channels' }), 'email, sms');
    await user.type(within(notify).getByRole('textbox', { name: 'Template' }), 'door-open');
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['actions']).toEqual([
      { on: 'raised', kind: 'popup', parameters: { userGroups: ['g1'] } },
      { on: 'acknowledged', kind: 'command', parameters: { target: { deviceId: 'd3' }, command: 'lock.lock' } },
      { on: 'raised', kind: 'notify', parameters: { channels: ['email', 'sms'], recipients: [], template: 'door-open' } },
    ]);
    expectNoUntranslatedText(actions);
  });

  it('UIF-U-083 overrides: levels, most-specific explanation, a new override is its own entry', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const overrides = await screen.findByTestId('overrides');
    expect(within(overrides).getByTestId('overrides-explanation').textContent).toBe(
      'The most specific override wins: device, then tag, then the deepest location.',
    );
    const lobby = await within(overrides).findByTestId('override-o1');
    const device = await within(overrides).findByTestId('override-o2');
    const cells = (row: HTMLElement) => within(row).getAllByRole('cell').map((cell) => plain(cell.textContent));
    expect(cells(lobby).slice(0, 4)).toEqual(['Campus › Building A › Lobby', 'Location', 'Inherit', '80']);
    expect(cells(device).slice(0, 4)).toEqual(['1 device', 'Device', 'Off', 'Inherit']);

    const user = userEvent.setup();
    await user.click(within(overrides).getByRole('button', { name: 'Add override' }));
    const dialog = await screen.findByRole('dialog', { name: 'New override' });
    await user.click(within(within(dialog).getByTestId('override-tags')).getByRole('checkbox', { name: 'Camera' }));
    await user.type(within(dialog).getByRole('spinbutton', { name: 'Priority' }), '20');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    const sent = lastEntry(h);
    expect(sent.ref.type).toBe('alarms.override');
    expect(sent.operation).toBe('create');
    expect(sent.content).toEqual({ rule: 'r1', appliesTo: { tagsAny: ['t-cam'] }, priority: 20 });
    expectNoUntranslatedText(overrides);
  });
});
