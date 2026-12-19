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
});
