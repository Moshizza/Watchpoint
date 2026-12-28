import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import type { AutomationRecord } from './automations/automationTypes.ts';
import { cameraType, renderAlarms, type AlarmOptions } from './test-support/alarms.tsx';
import { draftOf, entry as entryOf, problemOf } from './test-support/fixtures.tsx';
import type { StoredEntry } from './test-support/registry.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;
const n = (text: string) => ({ default: text, translations: {} });

/** Members at every level that no version knows yet: they have to come back word for word. */
const night: AutomationRecord = {
  id: 'a1',
  version: 4,
  canRun: true,
  document: {
    key: 'night',
    name: n('Night watch'),
    enabled: true,
    identity: 'robot',
    location: 'bldg',
    trigger: { kind: 'event', events: ['video.motion'], scope: { types: ['acme.camera'] }, laterTrigger: 1 },
    concurrency: { policy: 'parallel', laterRule: 'x' },
    variables: [{ name: 'count', type: 'int', initial: 0 }],
    nodes: [
      { id: 'check', type: 'if', condition: 'vars.count > 3', position: { x: 10, y: 20 } },
      { id: 'tell', type: 'raiseAlarm', text: 'Motion', priority: 200, laterMember: { deep: [1, 2] } },
      { id: 'dream', type: 'somethingNew', with: ['its', 'own'] },
      { id: 'done', type: 'end' },
    ],
    edges: [
      { from: 'check', branch: 'then', to: 'tell' },
      { from: 'check', branch: 'else', to: 'dream' },
      { from: 'tell', to: 'done' },
      { from: 'dream', to: 'done', laterEdge: true },
    ],
    laterDocument: { kept: ['word', 'for', 'word'] },
  },
};
const daily: AutomationRecord = {
  id: 'a2',
  version: 1,
  canRun: false,
  document: {
    key: 'daily',
    name: n('Daily round'),
    enabled: false,
    identity: 'robot',
    trigger: { kind: 'schedule', when: 'cron', cron: '0 6 * * *' },
    concurrency: { policy: 'skipIfRunning' },
    nodes: [{ id: 'done', type: 'end' }],
    edges: [],
  },
};

const lockType = {
  ...cameraType,
  commands: {
    'lock.unlock': {
      parameters: {
        type: 'object',
        properties: { seconds: { type: 'integer' }, note: { type: 'string' } },
        required: ['seconds'],
      },
    },
  },
};

async function render(options: AlarmOptions & { automations?: AutomationRecord[] } = {}) {
  const records = options.automations ?? [night, daily];
  // The page asks before the harness is there.
  const shown: { harness?: Awaited<ReturnType<typeof renderAlarms>> } = {};
  const harness = await renderAlarms({
    permissions: ['config.registry.view', 'config.automations.view', 'config.automations.edit', 'config.alarms.view'],
    draft: draftOf(),
    ...options,
    routes: {
      'GET /api/v1/automations/documents': () => records,
      'GET /api/v1/automations/documents/{id}': ({ params }) => records.find((r) => r.id === params['id']) ?? {},
      'GET /api/v1/automations/identities': () => [
        { id: 'robot', name: 'Robot', usable: true },
        { id: 'old', name: 'Old robot', usable: false },
      ],
      'GET /api/v1/types/{id}/versions/{version}': () => lockType,
      'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => {
        // What was saved in the draft is what the editor reads again.
        const stored = shown.harness?.stored.findLast((entry) => entry.ref.id === params['objectId']);
        if (stored !== undefined) {
          return {
            source: 'draft',
            document: { ref: stored.ref, content: stored.content, version: stored.baseVersion ?? 0 },
            liveVersion: stored.baseVersion ?? null,
          };
        }
        const found = records.find((r) => r.id === params['objectId']);
        return found === undefined
          ? { source: 'missing', document: null, liveVersion: null }
          : {
              source: 'live',
              document: {
                ref: { type: params['type'], id: found.id },
                content: found.document,
                version: found.version,
              },
              liveVersion: found.version,
            };
      },
      ...options.routes,
    },
  });
  shown.harness = harness;
  return harness;
}
type Harness = Awaited<ReturnType<typeof render>>;

const sent = (h: Harness) => h.stored.at(-1) as StoredEntry & { content: Record<string, unknown> };
async function saved(h: Harness, user: ReturnType<typeof userEvent.setup>) {
  const before = h.stored.length;
  await user.click(
    within(within(screen.getByTestId('object-editor')).getByRole('toolbar', { name: 'Editor actions' })).getByRole(
      'button',
      { name: 'Save' },
    ),
  );
  await waitFor(() => {
    expect(h.stored).toHaveLength(before + 1);
  });
  return sent(h).content;
}
const nodesOf = (content: Record<string, unknown>) => content['nodes'] as Record<string, unknown>[];
const edgesOf = (content: Record<string, unknown>) =>
  (content['edges'] as { from: string; to: string; branch?: string }[])
    .map((e) => `${e.from}${e.branch === undefined ? '' : `.${e.branch}`}>${e.to}`)
    .sort();
async function openStep(user: ReturnType<typeof userEvent.setup>, id: string) {
  const step = await screen.findByTestId(`step-${id}`);
  await waitFor(() => {
    expect(step.closest('fieldset')?.disabled ?? false).toBe(false);
  });
  const toggle = within(step)
    .getAllByRole('button')
    .find((button) => button.hasAttribute('aria-expanded'));
  if (toggle?.getAttribute('aria-expanded') === 'false') {
    await user.click(toggle);
  }
  return within(step).getAllByTestId('step-form')[0] as HTMLElement;
}
async function addStep(user: ReturnType<typeof userEvent.setup>, place: string, type: string) {
  await user.selectOptions(
    await screen.findByRole('combobox', { name: named(`Type of the new step: ${place}`) }),
    type,
  );
  await user.click(screen.getByRole('button', { name: named(`Add a step: ${place}`) }));
}

describe('the list of automations', () => {
  it('AUT-U-064 shows state, start and place, what cannot run, and what is only in the draft', async () => {
    const fresh = { ...daily.document, name: n('Only in the draft'), key: 'fresh' };
    await render({
      initialEntries: ['/config/automations'],
      draft: draftOf({
        entries: [{ ...entryOf('a9', 'create'), ref: { type: 'automations.automation', id: 'a9' } }],
      }),
      routes: {
        'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => ({
          source: 'draft',
          document: { ref: { type: params['type'], id: params['objectId'] }, content: fresh, version: 0 },
          liveVersion: null,
        }),
      },
    });
    const table = await screen.findByTestId('automations-table');
    const first = await within(table).findByTestId('automation-a1');
    await waitFor(() => {
      expect(plain(first.textContent)).toContain('Campus › Building A');
    });
    expect(plain(first.textContent)).toContain('OnEvent of a device');
    expect(within(first).queryByTestId('cannot-run')).toBeNull();
    const second = within(table).getByTestId('automation-a2');
    expect(plain(second.textContent)).toContain('OffTimeWhole site');
    expect(within(second).getByTestId('cannot-run')).toBeTruthy();
    expect((await within(table).findByTestId('automation-a9')).textContent).toContain('Only in the draft');
    expectNoUntranslatedText(table);

    const user = userEvent.setup();
    await user.selectOptions(screen.getByRole('combobox', { name: 'State' }), 'on');
    expect(within(table).queryByTestId('automation-a2')).toBeNull();
    await user.selectOptions(screen.getByRole('combobox', { name: 'State' }), 'all');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Started by' }), 'schedule');
    expect(within(table).queryByTestId('automation-a1')).toBeNull();
    await user.type(screen.getByRole('textbox', { name: 'Search automations' }), 'daily');
    expect(within(table).queryByTestId('automation-a9')).toBeNull();
    expect(within(table).getByTestId('automation-a2')).toBeTruthy();
  });

  it('AUT-U-064 without the right to change them there is nothing to create or duplicate', async () => {
    await render({ initialEntries: ['/config/automations'], permissions: ['config.automations.view'] });
    await screen.findByTestId('automation-a1');
    expect(screen.queryByRole('button', { name: 'New automation' })).toBeNull();
    expect(screen.queryByRole('button', { name: named('Duplicate Night watch') })).toBeNull();
  });

  it('AUT-U-065 a copy has its own key and name, is switched off, and keeps what no version knows', async () => {
    const h = await render({ initialEntries: ['/config/automations'] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: named('Duplicate Night watch') }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(sent(h).operation).toBe('create');
    expect(sent(h).ref.id).not.toBe('a1');
    expect(sent(h).content).toEqual({
      ...night.document,
      key: 'night.copy',
      name: n('Night watch (copy)'),
      enabled: false,
    });
  });

  it('AUT-U-065 a new automation starts switched off', async () => {
    const h = await render({ initialEntries: ['/config/automations'] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New automation' }));
    const general = await screen.findByTestId('automation-general');
    expect((within(general).getByRole('checkbox', { name: 'Switched on' }) as HTMLInputElement).checked).toBe(false);
    await user.type(within(general).getByRole('textbox', { name: 'Key' }), 'lights');
    await user.type(within(general).getAllByRole('textbox')[1] as HTMLElement, 'Lights');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Script user' }), 'robot');
    await addStep(user, 'Steps', 'wait');
    const content = await saved(h, user);
    expect(sent(h).operation).toBe('create');
    expect(content).toMatchObject({
      key: 'lights',
      enabled: false,
      identity: 'robot',
      concurrency: { policy: 'skipIfRunning' },
      nodes: [{ id: 'wait', type: 'wait', duration: 'PT10S' }],
    });
  });
});

describe('the editor of an automation', () => {
  it('AUT-U-066 a change of one field leaves everything else word for word', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const form = await openStep(user, 'tell');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Text of the alarm' }), {
      target: { value: 'Motion at night' },
    });
    const expected = structuredClone(night.document);
    nodesOf(expected)[1] = { ...nodesOf(expected)[1], text: 'Motion at night' };
    expect(await saved(h, user)).toEqual(expected);
  });

  it('AUT-U-066 a step and a start without a form are shown as they are, and kept', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const form = await openStep(user, 'dream');
    expect(within(form).getByTestId('kept').textContent).toContain('"its"');
    await user.click(screen.getByRole('checkbox', { name: 'Switched on' }));
    expect(await saved(h, user)).toEqual({ ...night.document, enabled: false });
    h.unmount();

    const other = await render({ initialEntries: ['/config/automations/a2'] });
    const trigger = await screen.findByTestId('automation-trigger');
    expect(within(trigger).getByTestId('kept').textContent).toContain('0 6 * * *');
    await openStep(user, 'done');
    await user.click(screen.getByRole('checkbox', { name: 'Switched on' }));
    expect(await saved(other, user)).toEqual({ ...daily.document, enabled: true });
  });

  it('AUT-U-067 the ways of a decision are shown with what follows, and a step goes where it is added', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const yes = await screen.findByTestId('way-check-then');
    expect(within(yes).getByTestId('step-tell')).toBeTruthy();
    expect(within(screen.getByTestId('way-check-else')).getByTestId('step-dream')).toBeTruthy();
    expectNoUntranslatedText(screen.getByTestId('automation-steps'));
    await openStep(user, 'tell');

    await addStep(user, 'Decide: yes or no (check): then', 'wait');
    expect(edgesOf(await saved(h, user))).toEqual(
      ['check.then>tell', 'check.else>dream', 'tell>wait', 'wait>done', 'dream>done'].sort(),
    );
    // One way ends the run instead of going on.
    await user.selectOptions(
      screen.getByRole('combobox', { name: named('What follows: Decide: yes or no (check): then') }),
      'stop',
    );
    expect(edgesOf(await saved(h, user))).not.toContain('wait>done');
    // Up, and out again.
    await user.click(screen.getByRole('button', { name: named('Move up: Wait (wait)') }));
    expect(edgesOf(await saved(h, user))).toContain('wait>tell');
    await user.click(screen.getByRole('button', { name: named('Remove: Wait (wait)') }));
    expect(edgesOf(await saved(h, user))).toContain('check.then>tell');
  });

  it('AUT-U-067 a decision is removed with its ways only after a question', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'check');
    await user.click(screen.getByRole('button', { name: named('Remove: Decide: yes or no (check)') }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getAllByRole('listitem')).toHaveLength(2);
    expect(screen.getByTestId('step-tell')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Remove all' }));
    const content = await saved(h, user);
    expect(nodesOf(content).map((node) => node['id'])).toEqual(['done']);
    expect(content['edges']).toEqual([]);
  });

  it('AUT-U-067 steps whose ways cross are not shown as a list; a form still changes one', async () => {
    const crossing = structuredClone(night);
    crossing.document['edges'] = [{ from: 'tell', to: 'dream' }];
    const h = await render({ initialEntries: ['/config/automations/a1'], automations: [crossing] });
    const user = userEvent.setup();
    expect(await screen.findByRole('note')).toBeTruthy();
    expect(screen.queryByTestId('add-step')).toBeNull();
    const form = await openStep(user, 'tell');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Text of the alarm' }), { target: { value: 'X' } });
    const content = await saved(h, user);
    expect(content['edges']).toEqual([{ from: 'tell', to: 'dream' }]);
    expect(nodesOf(content)[1]).toMatchObject({ text: 'X', laterMember: { deep: [1, 2] } });
  });

  it('AUT-U-068 a command: its devices, its settings by type, and placeholders as text', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    await addStep(user, 'Decide: yes or no (check): then', 'command');
    const form = await openStep(user, 'command');
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Which devices' }), 'trigger');
    await within(form).findByRole('option', { name: /lock\.unlock/ });
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Command' }), 'lock.unlock');
    const seconds = () => {
      const field = within(within(form).getByTestId('schema-field-seconds'));
      return field.queryByRole('spinbutton') ?? field.getByRole('textbox');
    };
    fireEvent.change(seconds(), { target: { value: '5' } });
    let step = nodesOf(await saved(h, user)).at(-1);
    expect(step).toEqual({
      id: 'command',
      type: 'command',
      target: { deviceId: '{{trigger.device}}' },
      command: 'lock.unlock',
      arguments: { seconds: 5 },
      await: 'completed',
    });
    await user.click(within(form).getByRole('checkbox', { name: 'Write the values as text, to use placeholders' }));
    fireEvent.change(seconds(), { target: { value: '{{vars.count}}' } });
    step = nodesOf(await saved(h, user)).at(-1);
    expect(step?.['arguments']).toEqual({ seconds: '{{vars.count}}' });
    fireEvent.change(seconds(), { target: { value: '7' } });
    step = nodesOf(await saved(h, user)).at(-1);
    expect(step?.['arguments']).toEqual({ seconds: 7 });
  });

  it('AUT-U-186 a new command never goes to every device because nobody chose', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    const place = 'Decide: yes or no (check): then';
    await addStep(user, place, 'command');
    expect(nodesOf(await saved(h, user)).at(-1)?.['target']).toEqual({ deviceId: '{{trigger.device}}' });
    const form = await openStep(user, 'command');
    const choice = within(form).getByRole('combobox', { name: 'Which devices' });
    const said = /Choose at least one device, place, type, category or tag/;
    expect(form.textContent).not.toMatch(said);
    await user.selectOptions(choice, 'selector');
    expect(form.textContent).toMatch(said);
    await user.click(within(form).getByRole('checkbox', { name: /Video/ }));
    expect(form.textContent).not.toMatch(said);
    expect(nodesOf(await saved(h, user)).at(-1)?.['target']).toEqual({ selector: { categories: ['video'] } });

    // Started by a person there is no such device: one is to be chosen.
    await user.selectOptions(screen.getByRole('combobox', { name: 'Started by' }), 'manual');
    await addStep(user, place, 'command');
    expect(nodesOf(await saved(h, user)).at(-1)?.['target']).toEqual({ deviceId: '' });
    expect((await openStep(user, 'command2')).textContent).toContain('Choose the device.');
  });

  it('AUT-U-068 the forms of the other steps write what the service reads', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const place = 'Decide: yes or no (check): then';
    await openStep(user, 'tell');
    await addStep(user, place, 'setVariable');
    let form = await openStep(user, 'setVariable');
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Variable' }), 'count');
    fireEvent.input(await within(form).findByRole('textbox', { name: 'New value' }), {
      target: { value: 'vars.count + 1' },
    });
    await addStep(user, place, 'notify');
    form = await openStep(user, 'notify');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Subject' }), { target: { value: 'Hello' } });
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Urgency' }), 'high');
    await user.selectOptions(within(form).getByRole('combobox', { name: 'When this step fails' }), 'continue');
    await addStep(user, place, 'if');
    form = await openStep(user, 'if');
    fireEvent.input(await within(form).findByRole('textbox', { name: 'Condition' }), {
      target: { value: 'vars.count == 1' },
    });
    const nodes = nodesOf(await saved(h, user)).slice(4);
    expect(nodes).toEqual([
      { id: 'setVariable', type: 'setVariable', variable: 'count', value: 'vars.count + 1' },
      {
        id: 'notify',
        type: 'notify',
        recipients: {},
        subject: 'Hello',
        text: '',
        priority: 'high',
        onFailure: 'continue',
      },
      { id: 'if', type: 'if', condition: 'vars.count == 1' },
    ]);
  });

  it('AUT-U-069 what starts it: another kind keeps the devices, and values to ask for', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    const trigger = screen.getByTestId('automation-trigger');
    const kind = within(trigger).getByRole('combobox', { name: 'Started by' });
    // Only the kinds with a form are offered.
    expect(within(kind).queryByRole('option', { name: 'Time' })).toBeNull();
    // What an automation cannot have is not offered.
    expect(within(trigger).queryByText('System events')).toBeNull();
    expect(within(trigger).queryByText('Without the tags')).toBeNull();
    await user.selectOptions(kind, 'alarm');
    await user.click(within(trigger).getByRole('checkbox', { name: 'Closed' }));
    fireEvent.change(within(trigger).getByRole('spinbutton', { name: 'Priority to' }), { target: { value: '300' } });
    expect((await saved(h, user))['trigger']).toEqual({
      kind: 'alarm',
      transitions: ['raised', 'closed'],
      maxPriority: 300,
      scope: { types: ['acme.camera'] },
    });
    await user.selectOptions(kind, 'manual');
    await user.click(within(trigger).getByRole('button', { name: 'Add a value' }));
    await user.type(within(trigger).getByRole('textbox', { name: 'Name' }), 'door');
    expect((await saved(h, user))['trigger']).toEqual({
      kind: 'manual',
      parameters: [{ name: 'door', type: 'string', required: true }],
    });
  });

  it('AUT-U-069 variables have a value of their type, and limits are written only when they are set', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    const variables = screen.getByTestId('automation-variables');
    await user.selectOptions(within(variables).getByRole('combobox', { name: 'Type' }), 'bool');
    await user.selectOptions(within(variables).getByRole('combobox', { name: 'Value at the start' }), 'true');
    const running = screen.getByTestId('automation-running');
    fireEvent.change(within(running).getByRole('spinbutton', { name: 'Steps in a run' }), { target: { value: '50' } });
    await user.selectOptions(
      within(running).getByRole('combobox', { name: 'When it is started again while it runs' }),
      'queue',
    );
    let content = await saved(h, user);
    expect(content['variables']).toEqual([{ name: 'count', type: 'bool', initial: true }]);
    expect(content['limits']).toEqual({ maxSteps: 50 });
    expect(content['concurrency']).toEqual({ policy: 'queue', laterRule: 'x' });
    fireEvent.change(within(running).getByRole('spinbutton', { name: 'Steps in a run' }), { target: { value: '' } });
    content = await saved(h, user);
    expect(content).not.toHaveProperty('limits');
  });

  it('AUT-U-070 says whose rights count, and shows a missing right at its step before the publish', async () => {
    const problem = problemOf(undefined, '/nodes/1/priority', 'error', 'aut.identity.missing_rights', {
      object: { type: 'automations.automation', id: 'a1' },
      args: { identity: 'Robot', permission: 'alarms.view', count: 2 },
    });
    const entry = { ...entryOf('a1'), ref: { type: 'automations.automation', id: 'a1' } };
    await render({
      initialEntries: ['/config/automations/a1'],
      routes: {
        'PUT /api/v1/drafts/{id}/entries': () => ({
          draft: draftOf({ version: 5, entries: [entry], problems: [problem] }),
          entry,
          problems: [problem],
        }),
      },
    });
    const identity = await screen.findByTestId('automation-identity');
    expect(identity.textContent).toContain('act with the rights of this user, not with yours');
    await within(identity).findByRole('option', { name: named('Old robot (cannot be used now)') });
    const user = userEvent.setup();
    const form = await openStep(user, 'tell');
    await user.click(screen.getByRole('checkbox', { name: 'Switched on' }));
    await user.click(
      within(screen.getByRole('toolbar', { name: 'Editor actions' })).getByRole('button', { name: 'Save' }),
    );
    const said = /Robot.*is not allowed to do this.*alarms\.view/;
    await waitFor(() => {
      expect(plain(form.textContent)).toMatch(said);
    });
    // Closed, the step still says it.
    const step = screen.getByTestId('step-tell');
    await user.click(within(step).getAllByRole('button')[0] as HTMLElement);
    expect(plain(step.textContent)).toMatch(said);
    expect(plain(screen.getByTestId('step-dream').textContent)).not.toMatch(said);
  });
});
