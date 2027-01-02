import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AlarmRuleRecord, RuleOverrideRecord } from './alarms/alarmApi.ts';
import { overridesData, proceduresData, renderAlarms, rule, rulesData } from './test-support/alarms.tsx';
import { draftOf, entry as entryOf, problemOf } from './test-support/fixtures.tsx';
import { dataTransfer, type StoredEntry } from './test-support/registry.tsx';

type Harness = Awaited<ReturnType<typeof renderAlarms>>;

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;
function defined<T>(value: T | null | undefined): T {
  if (value === null || value === undefined) {
    throw new Error('expected a value');
  }
  return value;
}
const save = () =>
  within(within(screen.getByTestId('object-editor')).getByRole('toolbar', { name: 'Editor actions' })).getByRole(
    'button',
    { name: 'Save' },
  );
/** The fields of the editor around `element` are open: the document is in the form. */
const formOpen = (element: HTMLElement) =>
  waitFor(() => {
    expect(element.closest('fieldset')?.disabled).toBe(false);
  });
const lastEntry = (h: Harness) => h.stored.at(-1) as StoredEntry & { content: Record<string, unknown> };
const previews = (h: Harness) =>
  h.server.requests.filter((r) => r.method === 'POST' && r.url.pathname === '/api/v1/alarm-rules/scope-preview');

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe('alarm rules list', () => {
  it('UIF-U-071 durations in the summaries of rules and overrides are written for people', async () => {
    const counted = (id: string, within: string) => ({
      ...rulesData[1],
      id,
      trigger: { type: 'count', kinds: ['doorPosition.forced'], count: 3, within, end: { type: 'manual' } },
    });
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules'],
      draft: draftOf(),
      rules: [counted('c1', 'PT10S'), counted('c2', 'PT1H30M'), counted('c3', 'PT0.5S')] as AlarmRuleRecord[],
    });
    const table = await screen.findByTestId('rules-table');
    const said = (id: string) => plain(within(within(table).getByTestId(id)).getByTestId('rule-trigger').textContent);
    await within(table).findByTestId('rule-c1');
    expect(said('rule-c1')).toMatch(/within 10 s$/);
    expect(said('rule-c2')).toMatch(/within 1 h 30 min$/);
    expect(said('rule-c3')).toMatch(/within 0\.5 s$/);
    h.unmount();

    await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      overrides: [{ ...overridesData[0], startDelay: 'PT45S', endDelay: 'PT2M' }] as RuleOverrideRecord[],
    });
    const row = await screen.findByTestId('override-o1');
    expect(plain(row.textContent)).toContain('45 s2 min');
  });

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

  it('UIF-U-127 the list shows the problem of a stored rule on that rule', async () => {
    await renderAlarms({ initialEntries: ['/config/alarm-rules'], draft: draftOf() });
    const table = await screen.findByTestId('rules-table');
    const faulty = await within(table).findByTestId('rule-r2');
    expect(plain((await within(faulty).findByTestId('rule-problem')).textContent)).toContain('ac.door');
    expect(within(within(table).getByTestId('rule-r1')).queryByTestId('rule-problem')).toBeNull();
  });

  it('UIF-U-072 duplicate creates a draft entry with a new key and name, then opens it', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules'],
      draft: draftOf(),
      rules: [
        rule('r1', 'Door unlocked', { templateKey: 'tpl.door' }),
        rule('r9', 'Copy taken', { key: 'rule.r1.copy' }),
      ],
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
      expect(document.getElementById('field-key-error')?.textContent).toBe('The value has the wrong format.');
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
    await formOpen(scope);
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

  it('UIF-U-254 after a device or a location is chosen or taken away the focus stays in that field', async () => {
    await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    await formOpen(await screen.findByTestId('rule-scope'));
    const user = userEvent.setup();

    const devices = screen.getByTestId('scope-devices');
    const search = within(devices).getByRole('textbox');
    await user.type(search, 'Camera');
    (await within(devices).findByRole('button', { name: 'Camera 1' })).focus();
    await user.keyboard('{Enter}');
    expect(document.activeElement).toBe(search);
    await user.click(await within(devices).findByRole('button', { name: /^Remove.*Camera 1/ }));
    expect(document.activeElement).toBe(search);

    const locations = screen.getByTestId('scope-locations');
    const place = within(locations).getByRole('combobox');
    await user.selectOptions(place, within(place).getAllByRole('option').at(-1) as HTMLElement);
    within(locations).getByRole('button', { name: 'Add' }).focus();
    await user.keyboard('{Enter}');
    expect(document.activeElement).toBe(place);
    await user.click(within(locations).getByRole('button', { name: /^Remove/ }));
    expect(document.activeElement).toBe(place);
  });

  it('UIF-U-075 trigger builder generates the CEL condition', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const trigger = await screen.findByTestId('rule-trigger');
    const generated = await within(trigger).findByTestId('generated-cel');
    expect(generated.textContent).toBe('device.lock.locked == false');
    // No client problem on a loaded valid trigger.
    expect(document.getElementById('trigger-problems')?.textContent ?? '').toBe('');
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
    await user.selectOptions(
      within(trigger).getByRole('combobox', { name: 'Property of row 1' }),
      'doorPosition.position',
    );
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
    expect((within(builder).getByRole('combobox', { name: 'Operator of row 1' }) as HTMLSelectElement).value).toBe(
      '>=',
    );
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
        ?.provideCompletionItems(defined(model), { lineNumber: 1, column: 8 })
        .suggestions.map((item) => (item as { label: string }).label);
      expect(items).toEqual(expect.arrayContaining(['lock', 'doorPosition', 'occupancy']));
    });
    fireEvent.input(code, { target: { value: 'device.lock.locked' } });
    const hover = h.monaco.hover.get('wp-cel')?.provideHover(defined(model), { lineNumber: 1, column: 15 }) as {
      contents: { value: string }[];
    } | null;
    expect(hover?.contents[0]?.value).toBe('**locked** · true/false');
  });

  it('UIF-U-239 a quote that opens a string offers values, the one that closes it offers nothing', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const extra = await screen.findByTestId('extra-condition');
    const code = await within(extra).findByRole('textbox', { name: 'Extra condition' });
    await waitFor(() => {
      expect(h.monaco.editors.some((editor) => editor.textarea === code)).toBe(true);
    });
    await formOpen(code);
    const model = defined(h.monaco.editors.find((candidate) => candidate.textarea === code)?.getModel());
    const offered = (source: string, triggerCharacter?: string) => {
      fireEvent.input(code, { target: { value: source } });
      const position = { lineNumber: 1, column: source.length + 1 };
      return h.monaco.completion.get('wp-cel')?.provideCompletionItems(model, position, { triggerCharacter })
        .suggestions.length;
    };
    await waitFor(() => {
      expect(offered('device.doorPosition.position == "', '"')).toBeGreaterThan(0);
    });
    expect(offered('device.doorPosition.position == "forced"', '"')).toBe(0);
    expect(offered('device.doorPosition.position == "a\\"b"', '"')).toBe(0);
    expect(
      offered('device.doorPosition.position == "forced" || device.doorPosition.position == "', '"'),
    ).toBeGreaterThan(0);
    // Asked for by hand, it still answers.
    expect(offered('device.doorPosition.position == "forced" ')).toBeGreaterThan(0);
  });

  it('UIF-U-078 type-check problems become editor markers and a translated list', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const extra = await screen.findByTestId('extra-condition');
    const code = await within(extra).findByRole('textbox', { name: 'Extra condition' });
    await waitFor(() => {
      expect(h.monaco.editors.some((editor) => editor.textarea === code)).toBe(true);
    });
    await formOpen(code);
    fireEvent.input(code, { target: { value: 'device.lock.locked == 3' } });
    const problems = within(extra).getByTestId('cel-problems');
    await waitFor(() => {
      expect(problems.children.length).toBeGreaterThan(0);
    });
    const model = defined(h.monaco.editors.find((editor) => editor.textarea === code)).getModel();
    await waitFor(() => {
      expect(h.monaco.markers.get(model)?.length).toBeGreaterThan(0);
    });
    const marker = defined(h.monaco.markers.get(model)?.[0]);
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

  it('UIF-U-155 a mistyped name is said with what may be meant; the fix puts it into the expression', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    const extra = await screen.findByTestId('extra-condition');
    const code = await within(extra).findByRole('textbox', { name: 'Extra condition' });
    await waitFor(() => {
      expect(h.monaco.editors.some((editor) => editor.textarea === code)).toBe(true);
    });
    await formOpen(code);
    fireEvent.input(code, { target: { value: 'device.lock.lockd == true && device.lock.locked' } });
    const problems = within(extra).getByTestId('cel-problems');
    await waitFor(() => {
      expect(plain(problems.textContent)).toContain('There is no property lock.lockd here. Did you mean lock.locked?');
    });
    await userEvent.setup().click(within(problems).getByRole('button', { name: /Use .?lock\.locked/ }));
    await waitFor(() => {
      expect(code).toHaveProperty('value', 'device.lock.locked == true && device.lock.locked');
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
          const problem = problemOf(undefined, '/lifecycle/maxShelve', 'error', 'alarms.rule.delay_range', {
            object: sent.ref,
          });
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
    await user.selectOptions(
      within(lifecycle).getByRole('combobox', { name: named('Unit of Maximum shelve time') }),
      'hours',
    );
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
    await user.click(
      within(within(escalation).getByTestId('escalation-step-1')).getByRole('button', { name: 'Move up' }),
    );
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

  const people = {
    'GET /api/v1/users': ({ url }: { url: URL }) => ({
      items: [{ id: 'u1', displayName: 'Olga Operator' }].filter((u) =>
        u.displayName.toLowerCase().includes(url.searchParams.get('text') ?? ''),
      ),
      nextCursor: null,
    }),
    'GET /api/v1/users/{id}': () => ({ id: 'u1', displayName: 'Olga Operator' }),
    'GET /api/v1/notification-contacts': () => ({ items: [{ id: 'c1', name: 'Insurer' }] }),
    'GET /api/v1/rosters': () => ({ items: [{ id: 'd1', name: 'Night watch' }] }),
  };

  it('UIF-U-156 an on-call roster is chosen by name and shown by name', async () => {
    const notify = (parameters: Record<string, unknown>) => ({ on: 'raised', kind: 'notify', parameters });
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      rules: [rule('r1', 'Door unlocked', { actions: [notify({ recipients: [{ user: 'u1' }] })] } as never)],
      routes: people,
    });
    const form = await screen.findByTestId('action-0-form');
    const user = userEvent.setup();
    await user.type(within(form).getByRole('searchbox'), 'night');
    await user.click(await within(form).findByRole('button', { name: /^Night watch/ }));
    expect(await within(form).findByRole('button', { name: /^Remove .*Night watch/ })).toBeTruthy();
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['actions']).toEqual([notify({ recipients: [{ user: 'u1' }, { roster: 'd1' }] })]);
  });

  it('UIF-U-173 a roster is told all at once or one after the other', async () => {
    const notify = (parameters: Record<string, unknown>) => ({ on: 'raised', kind: 'notify', parameters });
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      rules: [
        rule('r1', 'Door unlocked', {
          actions: [notify({ recipients: [{ user: 'u1' }, { step: '00:10:00', roster: 'd1' }] })],
        } as never),
      ],
      routes: people,
    });
    const step = await screen.findByTestId('step-d1');
    const minutes = within(step).getByRole<HTMLInputElement>('spinbutton');
    expect(minutes.value).toBe('10');
    const user = userEvent.setup();
    await user.clear(minutes);
    await user.type(minutes, '90');
    await user.click(save());
    await waitFor(() => {
      expect(lastEntry(h).content['actions']).toEqual([
        notify({ recipients: [{ user: 'u1' }, { roster: 'd1', step: '01:30:00' }] }),
      ]);
    });
    await user.selectOptions(within(step).getByRole('combobox'), 'all');
    await user.click(save());
    await waitFor(() => {
      expect(lastEntry(h).content['actions']).toEqual([notify({ recipients: [{ user: 'u1' }, { roster: 'd1' }] })]);
    });
  });

  it('UIF-U-152 a recipient that cannot be read is shown and can be taken away; nothing chosen is left out', async () => {
    const notify = (parameters: Record<string, unknown>) => ({ on: 'raised', kind: 'notify', parameters });
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      rules: [
        rule('r1', 'Door unlocked', {
          actions: [notify({ channels: ['email'], recipients: ['Guards', { user: 'u1' }] })],
        } as never),
      ],
      routes: people,
    });
    const form = await screen.findByTestId('action-0-form');
    expect(within(form).getByText('Cannot be read: choose again')).toBeTruthy();
    await within(form).findByText('Olga Operator');
    const user = userEvent.setup();
    await user.click(within(form).getByRole('button', { name: /^Remove .*Guards/ }));
    await user.click(within(form).getByRole('checkbox', { name: 'E-mail' }));
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['actions']).toEqual([notify({ recipients: [{ user: 'u1' }] })]);
  });

  it('UIF-U-219 a pop-up is for groups and for workstations, which are chosen by name', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      permissions: ['config.registry.view', 'config.alarms.view', 'config.alarms.edit', 'admin.workstations.view'],
      draft: draftOf(),
      routes: {
        ...people,
        'GET /api/v1/workstations': () => [
          { id: 'w1', name: 'Gate desk', revokedAt: null },
          { id: 'w2', name: 'Old desk', revokedAt: '2026-01-01T00:00:00Z' },
        ],
      },
    });
    const actions = await screen.findByTestId('actions');
    await within(screen.getByTestId('rule-general')).findByDisplayValue('Door unlocked');
    const user = userEvent.setup();
    await user.click(within(actions).getByRole('button', { name: 'Add action' }));
    const desks = within(await within(actions).findByTestId('action-0-workstations'));
    expect(desks.queryByRole('checkbox', { name: 'Old desk' })).toBeNull();
    await user.click(desks.getByRole('checkbox', { name: 'Gate desk' }));
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['actions']).toEqual([
      { on: 'raised', kind: 'popup', parameters: { userGroups: [], workstations: ['w1'] } },
    ]);
  });

  it('UIF-U-082 action forms per kind build the ALM parameters', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/alarm-rules/r1'], draft: draftOf(), routes: people });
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
    await user.click(within(notify).getByRole('checkbox', { name: 'E-mail' }));
    await user.click(within(notify).getByRole('checkbox', { name: 'SMS' }));
    const pick = async (text: string, name: RegExp) => {
      await user.type(within(notify).getByRole('searchbox'), text);
      await user.click(await within(notify).findByRole('button', { name }));
    };
    await pick('guar', /^Guards/);
    await pick('olga', /^Olga/);
    await pick('insurer', /^Insurer/);
    await pick('ops@site.test', /^ops@site.test/);
    await user.type(within(notify).getByRole('textbox', { name: 'Template' }), 'door-open');
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(lastEntry(h).content['actions']).toEqual([
      { on: 'raised', kind: 'popup', parameters: { userGroups: ['g1'] } },
      { on: 'acknowledged', kind: 'command', parameters: { target: { deviceId: 'd3' }, command: 'lock.lock' } },
      {
        on: 'raised',
        kind: 'notify',
        parameters: {
          channels: ['email', 'sms'],
          recipients: [
            { group: 'g1' },
            { user: 'u1' },
            { contact: 'c1' },
            { address: { channel: 'email', value: 'ops@site.test' } },
          ],
          template: 'door-open',
        },
      },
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
    const cells = (row: HTMLElement) =>
      within(row)
        .getAllByRole('cell')
        .map((cell) => plain(cell.textContent));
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

describe('procedure editor', () => {
  const stepIds = () =>
    within(screen.getByTestId('procedure-steps'))
      .getAllByRole('listitem')
      .filter((item) => item.dataset['testid']?.startsWith('step-') === true)
      .map((item) => item.dataset['testid']?.slice('step-'.length));
  const previewSteps = () =>
    within(screen.getByTestId('procedure-preview'))
      .getAllByTestId('procedure-step')
      .map((item) => item.dataset['step']);

  it('UIF-U-084 step kinds with their parameters', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/procedures/p1'], draft: draftOf() });
    const steps = await screen.findByTestId('procedure-steps');
    await within(steps).findByTestId('step-look');
    const user = userEvent.setup();
    await user.click(within(steps).getByRole('button', { name: 'Add step' }));
    const added = within(steps).getByTestId('step-step-5');
    await user.type(within(added).getByRole('textbox', { name: named('Text of step 5') }), 'Check the doors');
    await user.selectOptions(within(added).getByRole('combobox', { name: named('Kind of step 5') }), 'checklist');
    await user.type(within(added).getByRole('textbox', { name: named('Item 1') }), 'North door');
    await user.click(within(added).getByRole('button', { name: 'Add item' }));
    await user.type(within(added).getByRole('textbox', { name: named('Item 2') }), 'South door');

    await user.click(within(steps).getByRole('button', { name: 'Add step' }));
    const input = within(steps).getByTestId('step-step-6');
    await user.selectOptions(within(input).getByRole('combobox', { name: named('Kind of step 6') }), 'input');
    await user.selectOptions(within(input).getByRole('combobox', { name: 'Input type' }), 'number');
    await user.click(within(input).getByRole('checkbox', { name: 'Mandatory' }));

    await user.click(within(steps).getByRole('button', { name: 'Add step' }));
    const wait = within(steps).getByTestId('step-step-7');
    await user.selectOptions(within(wait).getByRole('combobox', { name: named('Kind of step 7') }), 'wait');
    const duration = within(wait).getByRole('spinbutton', { name: 'Wait' });
    await user.clear(duration);
    await user.type(duration, '5');
    expect(Object.fromEntries(procedureKinds(steps))).toMatchObject({ 'step-5': 'checklist', 'step-6': 'input' });

    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    const sent = lastEntry(h);
    expect(sent.ref).toEqual({ type: 'alarms.procedure', id: 'p1' });
    const saved = (sent.content['steps'] as { id: string }[]).slice(4);
    expect(saved).toEqual([
      {
        id: 'step-5',
        kind: 'checklist',
        label: { default: 'Check the doors', translations: {} },
        mandatory: true,
        parameters: {
          items: [
            { default: 'North door', translations: {} },
            { default: 'South door', translations: {} },
          ],
        },
        branches: null,
      },
      {
        id: 'step-6',
        kind: 'input',
        label: { default: '', translations: {} },
        mandatory: false,
        parameters: { type: 'number' },
        branches: null,
      },
      {
        id: 'step-7',
        kind: 'wait',
        label: { default: '', translations: {} },
        mandatory: true,
        parameters: { duration: 'PT5M' },
        branches: null,
      },
    ]);
    expectNoUntranslatedText(steps);
  });

  it('UIF-U-085 reorder steps by drag-and-drop and by keyboard', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/procedures/p1'], draft: draftOf() });
    const steps = await screen.findByTestId('procedure-steps');
    await within(steps).findByTestId('step-look');
    expect(stepIds()).toEqual(['look', 'real', 'call', 'close']);

    const transfer = dataTransfer();
    fireEvent.dragStart(within(steps).getByTestId('handle-call'), { dataTransfer: transfer });
    fireEvent.dragOver(within(steps).getByTestId('step-look'), { dataTransfer: transfer });
    fireEvent.drop(within(steps).getByTestId('step-look'), { dataTransfer: transfer });
    expect(stepIds()).toEqual(['call', 'look', 'real', 'close']);
    expect(plain(screen.getByTestId('move-announcement').textContent)).toBe('Call the guard moved to position 1 of 4.');

    const handle = within(steps).getByTestId('handle-close');
    handle.focus();
    const user = userEvent.setup();
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(stepIds()).toEqual(['call', 'look', 'close', 'real']);
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(stepIds()).toEqual(['call', 'close', 'look', 'real']);
    expect(plain(screen.getByTestId('move-announcement').textContent)).toBe(
      'Close the alarm moved to position 2 of 4.',
    );
    expect(plain(handle.getAttribute('aria-label'))).toBe('Step 2: Close the alarm. Alt+Up or Alt+Down to move.');
    await user.click(within(within(steps).getByTestId('step-call')).getByRole('button', { name: 'Move down' }));
    expect(stepIds()).toEqual(['close', 'call', 'look', 'real']);
    expect(previewSteps()[0]).toBe('close');

    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect((lastEntry(h).content['steps'] as { id: string }[]).map((step) => step.id)).toEqual([
      'close',
      'call',
      'look',
      'real',
    ]);
  });

  it('UIF-U-086 conditional visibility: a branch skips the steps up to its target', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/procedures/p1'], draft: draftOf() });
    const steps = await screen.findByTestId('procedure-steps');
    const branches = await within(steps).findByTestId('branches-real');
    expect(
      (within(branches).getByRole('combobox', { name: named('Answer of branch 1') }) as HTMLSelectElement).value,
    ).toBe('no');
    const target = within(branches).getByRole('combobox', { name: named('Go to step (branch 1)') });
    expect((target as HTMLSelectElement).value).toBe('close');
    // Only later steps can be targets: branches jump forward (ALM §12).
    expect(
      within(target)
        .getAllByRole('option')
        .map((option) => option.textContent),
    ).toEqual(['Call the guard', 'Close the alarm']);
    const user = userEvent.setup();
    const preview = screen.getByTestId('procedure-preview');
    await user.click(within(preview).getAllByTestId('step-done')[0] as HTMLElement);
    await user.click(within(preview).getByTestId('step-choice-no'));
    expect(previewSteps()).toEqual(['look', 'real', 'close']);
    await user.click(within(preview).getByTestId('step-choice-yes'));
    expect(previewSteps()).toEqual(['look', 'real', 'call', 'close']);

    await user.click(within(branches).getByRole('button', { name: 'Add branch' }));
    await user.selectOptions(within(branches).getByRole('combobox', { name: named('Go to step (branch 2)') }), 'call');
    await user.selectOptions(within(branches).getByRole('combobox', { name: named('Answer of branch 2') }), 'yes');
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect((lastEntry(h).content['steps'] as { branches?: unknown }[])[1]?.branches).toEqual([
      { answer: 'no', gotoStepId: 'close' },
      { answer: 'yes', gotoStepId: 'call' },
    ]);
  });

  it('UIF-U-182 an action step starts an automation instead of a command, and keeps one it cannot name', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/procedures/p1'],
      draft: draftOf(),
      routes: {
        'GET /api/v1/automations': () => [
          { id: 'a-1', name: { default: 'Lock down', translations: {} }, trigger: 'manual' },
          { id: 'a-2', name: { default: 'At night', translations: {} }, trigger: 'schedule' },
        ],
      },
      procedures: [
        {
          id: 'p1',
          name: { default: 'Break-in', translations: {} },
          steps: [
            {
              id: 'one',
              kind: 'action',
              label: { default: 'First', translations: {} },
              mandatory: false,
              parameters: { command: { path: 'lock.lock' } },
            },
            {
              id: 'two',
              kind: 'action',
              label: { default: 'Second', translations: {} },
              mandatory: false,
              parameters: { automation: 'gone' },
            },
          ],
          version: 1,
        },
      ],
    });
    const user = userEvent.setup();
    const kinds = await screen.findAllByRole('combobox', { name: 'Action' });
    expect((kinds[1] as HTMLSelectElement).value).toBe('automation');
    expect((screen.getByRole('combobox', { name: 'Automation to start' }) as HTMLSelectElement).value).toBe('gone');
    await user.selectOptions(kinds[0] as HTMLElement, 'automation');
    const chosen = screen.getAllByRole('combobox', { name: 'Automation to start' })[0] as HTMLElement;
    await within(chosen).findByRole('option', { name: 'Lock down' });
    expect(within(chosen).queryByRole('option', { name: 'At night' })).toBeNull();
    await user.selectOptions(chosen, 'a-1');
    await user.click(screen.getByRole('button', { name: /^Save/ }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect((lastEntry(h).content['steps'] as { parameters: unknown }[]).map((s) => s.parameters)).toEqual([
      { automation: 'a-1' },
      { automation: 'gone' },
    ]);
  });

  it('UIF-U-087 preview runs the procedure with the operator runner in test mode', async () => {
    const h = await renderAlarms({
      initialEntries: ['/config/procedures/p1'],
      draft: draftOf(),
      procedures: [
        {
          id: 'p1',
          name: { default: 'Lock down', translations: {} },
          steps: [
            {
              id: 'lock',
              kind: 'action',
              label: { default: 'Lock the door', translations: {} },
              mandatory: true,
              parameters: { command: { path: 'lock.lock' } },
            },
            {
              id: 'tick',
              kind: 'checklist',
              label: { default: 'Check', translations: {} },
              mandatory: false,
              parameters: { items: [{ default: 'Badge', translations: {} }] },
            },
          ],
          version: 1,
        },
      ],
    });
    const preview = await screen.findByTestId('procedure-preview');
    const runner = await within(preview).findByTestId('procedure');
    expect(within(runner).getByTestId('procedure-progress').getAttribute('aria-valuenow')).toBe('0');
    const user = userEvent.setup();
    const run = await within(runner).findByTestId('step-run');
    const before = h.server.requests.length;
    await user.click(run);
    expect(within(runner).getByTestId('procedure-progress').getAttribute('aria-valuenow')).toBe('1');
    // Test mode: the action step answers locally, without asking for or sending the device command.
    expect(h.server.requests.slice(before).filter((r) => r.url.pathname.startsWith('/api/v1/devices'))).toEqual([]);
    await user.click(within(preview).getByRole('button', { name: 'Restart preview' }));
    expect(within(runner).getByTestId('procedure-progress').getAttribute('aria-valuenow')).toBe('0');
    expect(h.stored).toHaveLength(0);
  });

  it('UIF-U-088 instruction texts are localized: translations edited and shown in the user language', async () => {
    const h = await renderAlarms({ initialEntries: ['/config/procedures/p1'], draft: draftOf() });
    const step = await screen.findByTestId('step-look');
    const user = userEvent.setup();
    await user.click(within(step).getByRole('radio', { name: 'fr' }));
    await user.type(within(step).getByTestId('localized-trans-input-fr'), 'Regarder la caméra');
    await user.click(save());
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect((lastEntry(h).content['steps'] as { label: unknown }[])[0]?.label).toEqual({
      default: 'Look at the camera',
      translations: { fr: 'Regarder la caméra' },
    });
    h.unmount();

    const translated = structuredClone(proceduresData);
    defined(defined(translated[0]).steps[0]).label = {
      default: 'Look at the camera',
      translations: { fr: 'Regarder la caméra' },
    };
    await renderAlarms({
      culture: 'fr',
      initialEntries: ['/config/procedures/p1'],
      draft: draftOf(),
      procedures: translated,
    });
    const preview = await screen.findByTestId('procedure-preview');
    expect(await within(preview).findByText('Regarder la caméra')).toBeTruthy();
    expect(within(preview).getByText('Close the alarm')).toBeTruthy();
    expectNoUntranslatedText(screen.getByTestId('procedure-steps'));
  });
});

describe('saving and layout', () => {
  const physical = /\b(text-left|text-right|ml-\S+|mr-\S+|pl-\S+|pr-\S+|left-\S+|right-\S+|float-left|float-right)\b/;

  it('UIF-U-089 the rule editor saves to the draft even with problems, shown on the fields', async () => {
    const puts: StoredEntry[] = [];
    const conditionProblem = problemOf(undefined, '/trigger/condition', 'error', 'alarms.rule.condition_not_bool', {
      object: { type: 'alarms.rule', id: 'r1' },
    });
    await renderAlarms({
      initialEntries: ['/config/alarm-rules/r1'],
      draft: draftOf(),
      routes: {
        'PUT /api/v1/drafts/{id}/entries': ({ body }) => {
          puts.push(body as StoredEntry);
          const entry = { ...entryOf('r1'), ref: { type: 'alarms.rule', id: 'r1' } };
          return {
            draft: draftOf({ version: 5, entries: [entry], problems: [conditionProblem] }),
            entry,
            problems: [conditionProblem],
          };
        },
      },
    });
    const trigger = await screen.findByTestId('trigger-editor');
    const user = userEvent.setup();
    await user.click(within(trigger).getByRole('switch', { name: 'Advanced (CEL)' }));
    const code = await within(trigger).findByRole('textbox', { name: 'Condition' });
    fireEvent.input(code, { target: { value: 'device.occupancy.count + 1' } });
    // The client type-check flags it but does not block the save: the draft holds work in progress (CFG §5).
    await waitFor(() => {
      expect(within(trigger).getByTestId('cel-problems').children.length).toBeGreaterThan(0);
    });
    expect((save() as HTMLButtonElement).disabled).toBe(false);
    await user.click(save());
    await waitFor(() => {
      expect(puts).toHaveLength(1);
    });
    expect(puts[0]?.content).toMatchObject({ trigger: { type: 'state', condition: 'device.occupancy.count + 1' } });
    expect(await screen.findByText('Saved in the draft.')).toBeTruthy();
    await waitFor(() => {
      expect(document.getElementById('trigger-problems')?.textContent).toBe(
        'The condition must evaluate to true or false.',
      );
    });
    expect(within(screen.getByTestId('draft-bar')).getByTestId('draft-entries').textContent).toBe('1 change');
  });

  it('UIF-U-090 RTL: CEL code stays left-to-right; rule and procedure editors use logical layout', async () => {
    const h = await renderAlarms({ culture: 'ar', initialEntries: ['/config/alarm-rules/r1'], draft: draftOf() });
    expect((await screen.findByTestId('app-shell')).getAttribute('dir')).toBe('rtl');
    const editor = await screen.findByTestId('object-editor');
    const generated = await within(editor).findByTestId('generated-cel');
    expect(generated.getAttribute('dir')).toBe('ltr');
    const extra = within(editor).getByTestId('extra-condition');
    const monaco = within(extra).getByTestId('cel-monaco');
    expect(monaco.getAttribute('dir')).toBe('ltr');
    await waitFor(() => {
      expect(monaco.querySelector('textarea')).not.toBeNull();
    });
    expect(editor.innerHTML).not.toMatch(physical);
    for (const section of [
      'rule-general',
      'rule-scope',
      'rule-trigger',
      'rule-lifecycle',
      'rule-escalation',
      'rule-actions',
    ]) {
      expectNoUntranslatedText(within(editor).getByTestId(section));
    }
    h.unmount();

    await renderAlarms({ culture: 'ar', initialEntries: ['/config/procedures/p1'], draft: draftOf() });
    const steps = await screen.findByTestId('procedure-steps');
    await within(steps).findByTestId('step-look');
    const procedure = screen.getByTestId('object-editor');
    expect(procedure.closest('[dir]')?.getAttribute('dir')).toBe('rtl');
    expect(procedure.innerHTML).not.toMatch(physical);
    expectNoUntranslatedText(steps);
    // Up and down stay up and down in RTL: the keyboard reorder does not depend on the direction.
    within(steps).getByTestId('handle-close').focus();
    await userEvent.setup().keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(
      within(steps)
        .getAllByRole('listitem')
        .filter((item) => item.dataset['testid']?.startsWith('step-') === true)
        .map((item) => item.dataset['testid']),
    ).toEqual(['step-look', 'step-real', 'step-close', 'step-call']);
  });
});

function procedureKinds(steps: HTMLElement): [string, string][] {
  return within(steps)
    .getAllByRole('combobox')
    .filter(
      (select) =>
        (select.getAttribute('aria-label') ?? '').length > 0 && select.closest('li')?.dataset['testid'] !== undefined,
    )
    .filter((select) => /Kind of step/.test(plain(select.getAttribute('aria-label'))))
    .map((select) => [
      select.closest('li')?.dataset['testid']?.slice('step-'.length) ?? '',
      (select as HTMLSelectElement).value,
    ]);
}
