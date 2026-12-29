import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { describe, expect, it } from 'vitest';
import type { AutomationRecord } from './automations/automationTypes.ts';
import { fillTemplate, missingAnswers, type AutomationTemplate } from './automations/templates.ts';
import { cameraType, renderAlarms, type AlarmOptions } from './test-support/alarms.tsx';
import { draftOf, entry as entryOf, problemOf } from './test-support/fixtures.tsx';
import type { StoredEntry } from './test-support/registry.tsx';
// Answers of a real node with the simulator: `POST /automations/{id}/test` and `GET /events`.
import real from './automations/test-run.testdata.json' with { type: 'json' };
import lockdown from '../../../../service/Watchpoint.Automations/Templates/1-lockdown.json' with { type: 'json' };
import fireDoors from '../../../../service/Watchpoint.Automations/Templates/2-fire-doors.json' with { type: 'json' };
import doorForced from '../../../../service/Watchpoint.Automations/Templates/3-door-forced.json' with { type: 'json' };
import eveningArming from '../../../../service/Watchpoint.Automations/Templates/4-evening-arming.json' with { type: 'json' };
import carParkFull from '../../../../service/Watchpoint.Automations/Templates/5-car-park-full.json' with { type: 'json' };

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
    // As a node answers for `ac.door` (GET /types/ac.door/versions/{version}).
    'openable.open': {
      path: 'openable.open',
      parameters: {
        type: 'object',
        properties: { duration: { type: 'duration', minimum: 'PT1S', maximum: 'PT60S', default: 'PT5S' } },
      },
      risk: 'sensitive',
    },
    'doorMode.setMode': {
      path: 'doorMode.setMode',
      parameters: {
        type: 'object',
        properties: {
          mode: { type: 'string', enum: ['normal', 'unlocked', 'lockedDown', 'emergencyOpen', 'emergencyClose'] },
          until: { type: 'timestamp' },
        },
        required: ['mode'],
      },
      risk: 'sensitive',
    },
    'lock.unlock': {
      parameters: {
        type: 'object',
        properties: { seconds: { type: 'integer', minimum: 1, maximum: 60 }, note: { type: 'string' } },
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
    // A person reads `10 s`, the document holds `PT10S`.
    expect(plain(screen.getByTestId('step-wait').textContent)).toContain('10 s');
    expect(screen.getByTestId('step-wait').textContent).not.toContain('PT');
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

    const later = { ...daily, document: { ...daily.document, trigger: { kind: 'tide', high: ['spring'] } } };
    const other = await render({ initialEntries: ['/config/automations/a2'], automations: [later] });
    const trigger = await screen.findByTestId('automation-trigger');
    expect(within(trigger).getByTestId('kept').textContent).toContain('"spring"');
    await openStep(user, 'done');
    await user.click(screen.getByRole('checkbox', { name: 'Switched on' }));
    expect(await saved(other, user)).toEqual({ ...later.document, enabled: true });
  });

  it('AUT-U-067 the ways of a decision are shown with what follows, and a step goes where it is added', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const yes = await screen.findByTestId('way-check-then');
    expect(within(yes).getByTestId('step-tell')).toBeTruthy();
    expect(within(screen.getByTestId('way-check-else')).getByTestId('step-dream')).toBeTruthy();
    expectNoUntranslatedText(screen.getByTestId('automation-steps'));
    await openStep(user, 'tell');

    await addStep(user, 'Decide: yes or no (check): Yes', 'wait');
    expect(edgesOf(await saved(h, user))).toEqual(
      ['check.then>tell', 'check.else>dream', 'tell>wait', 'wait>done', 'dream>done'].sort(),
    );
    // One way ends the run instead of going on.
    await user.selectOptions(
      screen.getByRole('combobox', { name: named('What follows: Decide: yes or no (check): Yes') }),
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
    await addStep(user, 'Decide: yes or no (check): Yes', 'command');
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
    const place = 'Decide: yes or no (check): Yes';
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
    const place = 'Decide: yes or no (check): Yes';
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

  it('AUT-U-189 times: of the day on some weekdays, by a calendar, by the sun where the place is, or as cron', async () => {
    const h = await render({
      initialEntries: ['/config/automations/a2'],
      routes: {
        'GET /api/v1/site': () => ({
          id: 's',
          name: n('Site'),
          defaultTimezone: 'Africa/Casablanca',
          coordinates: { latitude: 33.5, longitude: -7.6 },
          version: 1,
        }),
      },
    });
    const user = userEvent.setup();
    await openStep(user, 'done');
    const trigger = screen.getByTestId('automation-trigger');
    const when = within(trigger).getByRole('combobox', { name: 'When' }) as HTMLSelectElement;
    expect(when.value).toBe('daily');
    fireEvent.change(within(trigger).getByLabelText('Time'), { target: { value: '18:45' } });
    await user.click(within(trigger).getByRole('checkbox', { name: 'Saturday' }));
    await user.click(within(trigger).getByRole('checkbox', { name: 'Sunday' }));
    expectNoUntranslatedText(trigger);
    expect((await saved(h, user))['trigger']).toEqual({ kind: 'schedule', when: 'cron', cron: '45 18 * * 1,2,3,4,5' });

    await user.selectOptions(when, 'cron');
    fireEvent.change(within(trigger).getByRole('textbox', { name: 'Times as cron' }), {
      target: { value: '*/10 8-17 1 * *' },
    });
    expect((await saved(h, user))['trigger']).toEqual({ kind: 'schedule', when: 'cron', cron: '*/10 8-17 1 * *' });

    await user.selectOptions(when, 'calendar');
    await user.type(within(trigger).getByRole('textbox', { name: 'Key of the calendar' }), 'nights');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'When a period' }), 'both');
    expect((await saved(h, user))['trigger']).toEqual({
      kind: 'schedule',
      when: 'calendar',
      calendar: 'nights',
      edge: 'both',
    });

    await user.selectOptions(when, 'sun');
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Before or after' }), 'before');
    await user.selectOptions(within(trigger).getAllByRole('combobox', { name: /unit/i })[0] as HTMLElement, 'minutes');
    fireEvent.change(within(trigger).getByRole('spinbutton', { name: 'Time apart' }), { target: { value: '30' } });
    expect((await saved(h, user))['trigger']).toEqual({
      kind: 'schedule',
      when: 'sun',
      event: 'sunset',
      offset: '-PT30M',
      latitude: 33.5,
      longitude: -7.6,
    });
    await user.selectOptions(within(trigger).getByRole('combobox', { name: 'Before or after' }), 'after');
    expect(((await saved(h, user))['trigger'] as { offset: string }).offset).toBe('PT30M');
  });

  it('AUT-U-190 the end of a command and maintenance as what starts it', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    const trigger = screen.getByTestId('automation-trigger');
    const kind = within(trigger).getByRole('combobox', { name: 'Started by' });
    await user.selectOptions(kind, 'commandResult');
    await user.click(await within(trigger).findByRole('checkbox', { name: /lock\.unlock/ }));
    await user.click(within(trigger).getByRole('checkbox', { name: 'succeeded' }));
    await user.click(within(trigger).getByRole('checkbox', { name: 'got no answer in time' }));
    expectNoUntranslatedText(trigger);
    expect((await saved(h, user))['trigger']).toEqual({
      kind: 'commandResult',
      commands: ['lock.unlock'],
      outcomes: ['timedOut'],
      scope: { types: ['acme.camera'] },
    });
    await user.selectOptions(kind, 'maintenance');
    await user.click(within(trigger).getByRole('checkbox', { name: 'ends' }));
    expect((await saved(h, user))['trigger']).toEqual({ kind: 'maintenance', changes: ['started', 'ended'] });
  });

  it('AUT-U-191 the secret of a webhook: only of a published one, after a proof, and shown once', async () => {
    const hook = { ...daily, document: { ...daily.document, trigger: { kind: 'webhook' } } };
    const permissions = ['config.automations.view', 'config.automations.edit', 'automations.run'];
    const proofs: unknown[] = [];
    const h = await render({
      initialEntries: ['/config/automations/a2'],
      automations: [hook],
      permissions,
      routes: {
        'POST /api/v1/auth/step-up': () => ({ stepUpToken: 'proof-1', expiresAt: '2030-01-01T00:00:00Z' }),
        'POST /api/v1/automations/{id}/hook-secret': ({ body }) => {
          proofs.push(body);
          return { path: '/api/v1/automations/hooks/a2', secret: 'only-once' };
        },
      },
    });
    const user = userEvent.setup();
    const panel = await screen.findByTestId('webhook-secret');
    expect(panel.textContent).toContain('/api/v1/automations/hooks/a2');
    await user.click(await within(panel).findByRole('button', { name: 'Make a new secret' }));
    expect(proofs).toEqual([]);
    const dialog = await screen.findByRole('dialog');
    await user.type(within(dialog).getByLabelText('Password'), 'secret');
    await user.click(within(dialog).getByRole('button', { name: 'Verify' }));
    expect((await within(panel).findByRole('status')).textContent).toContain('only-once');
    expect(proofs).toEqual([{ stepUpToken: 'proof-1' }]);
    // It is no part of the document.
    expect(h.stored).toEqual([]);
    h.unmount();

    // Not published with this start yet, and without the right to start it.
    const first = await render({ initialEntries: ['/config/automations/a1'], permissions });
    await openStep(user, 'tell');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Started by' }), 'webhook');
    await waitFor(() => {
      expect(screen.getByTestId('webhook-secret').textContent).toContain('once the automation is published');
    });
    expect(screen.queryByRole('button', { name: 'Make a new secret' })).toBeNull();
    first.unmount();
    await render({ initialEntries: ['/config/automations/a2'], automations: [hook] });
    await waitFor(() => {
      expect(screen.getByTestId('webhook-secret').textContent).toContain('you need the right');
    });
    expect(screen.queryByRole('button', { name: 'Make a new secret' })).toBeNull();
  });

  it('AUT-U-192 after {{ the names known at the step are offered, by keyboard and by mouse', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const form = await openStep(user, 'tell');
    const text = within(form).getByRole('textbox', { name: 'Text of the alarm' });
    await user.clear(text);
    await user.type(text, 'At {{{{dev');
    const list = await within(form).findByRole('listbox');
    expect(
      within(list)
        .getAllByRole('option')
        .map((option) => option.textContent),
    ).toEqual(['trigger.deviceName', 'trigger.device']);
    expect(text.getAttribute('aria-activedescendant')).toBe(within(list).getAllByRole('option')[0]?.id);
    await user.keyboard('{ArrowDown}{Enter}');
    expect((text as HTMLInputElement).value).toBe('At {{trigger.device}}');
    expect(within(form).queryByRole('listbox')).toBeNull();
    await user.type(text, ' {{{{vars');
    await user.click(await within(form).findByRole('option', { name: 'vars.count' }));
    expect(nodesOf(await saved(h, user))[1]?.['text']).toBe('At {{trigger.device}} {{vars.count}}');
    // Closed without a choice, what was typed stays.
    await user.type(text, ' {{{{time');
    await user.keyboard('{Escape}');
    expect(within(form).queryByRole('listbox')).toBeNull();
    expect((text as HTMLInputElement).value).toBe('At {{trigger.device}} {{vars.count}} {{time');
  });

  it('AUT-U-193 the alarm steps are about the alarm of the start, or one a step before raised', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const place = 'Decide: yes or no (check): Yes';
    await openStep(user, 'tell');
    await addStep(user, place, 'comment');
    let form = await openStep(user, 'comment');
    const which = within(form).getByRole('combobox', { name: 'Which alarm' });
    expect(within(which).queryByRole('option', { name: 'The alarm that started it' })).toBeNull();
    await user.selectOptions(which, '{{steps.tell.alarm}}');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Comment' }), { target: { value: 'Seen' } });
    await user.selectOptions(screen.getByRole('combobox', { name: 'Started by' }), 'alarm');
    await addStep(user, place, 'closeAlarm');
    form = await openStep(user, 'closeAlarm');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Report' }), { target: { value: 'Nothing' } });
    await addStep(user, place, 'updateAlarm');
    form = await openStep(user, 'updateAlarm');
    // Nothing is changed that nobody chose.
    expect(nodesOf(await saved(h, user)).at(-1)).toEqual({
      id: 'updateAlarm',
      type: 'updateAlarm',
      alarm: '{{trigger.alarm}}',
    });
    expect(form.textContent).toContain('After {{ the names');
    fireEvent.change(within(form).getByRole('spinbutton', { name: 'New priority' }), { target: { value: '900' } });
    expectNoUntranslatedText(form);
    expect(nodesOf(await saved(h, user)).slice(4)).toEqual([
      { id: 'comment', type: 'comment', alarm: '{{steps.tell.alarm}}', text: 'Seen' },
      { id: 'closeAlarm', type: 'closeAlarm', alarm: '{{trigger.alarm}}', report: 'Nothing' },
      { id: 'updateAlarm', type: 'updateAlarm', alarm: '{{trigger.alarm}}', priority: 900 },
    ]);
    // On the other way no step raised one.
    await addStep(user, 'Decide: yes or no (check): No', 'comment');
    form = await openStep(user, 'comment2');
    expect(within(form).queryByRole('option', { name: named('The alarm of the step tell') })).toBeNull();
  });

  it('AUT-U-194 a question: who is asked, its languages, its answers and the one that counts without an answer', async () => {
    const h = await render({
      initialEntries: ['/config/automations/a1'],
      permissions: [
        'config.registry.view',
        'config.automations.view',
        'config.automations.edit',
        'admin.workstations.view',
      ],
      routes: {
        'GET /api/v1/workstations': () => [
          { id: 'w1', name: 'Gate', revokedAt: null },
          { id: 'w2', name: 'Gone', revokedAt: '2026-01-01T00:00:00Z' },
        ],
      },
    });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    await addStep(user, 'Decide: yes or no (check): Yes', 'askOperator');
    const form = await openStep(user, 'askOperator');
    await user.click(await within(form).findByRole('checkbox', { name: 'Gate' }));
    expect(within(form).queryByRole('checkbox', { name: 'Gone' })).toBeNull();
    fireEvent.change(within(form).getByRole('textbox', { name: 'Question' }), { target: { value: 'Open?' } });
    fireEvent.change(within(form).getByLabelText('French'), { target: { value: 'Ouvrir ?' } });
    await user.selectOptions(within(form).getByRole('combobox', { name: 'When nobody answers in time' }), 'no');
    expectNoUntranslatedText(form);
    const asked = {
      id: 'askOperator',
      type: 'askOperator',
      audience: { workstations: ['w1'] },
      text: { default: 'Open?', translations: { fr: 'Ouvrir ?' } },
      timeout: 'PT5M',
    };
    expect(nodesOf(await saved(h, user)).at(-1)).toEqual({ ...asked, kind: 'confirm', default: 'no' });

    await user.selectOptions(within(form).getByRole('combobox', { name: 'Answer' }), 'choose');
    await user.selectOptions(within(form).getByRole('combobox', { name: 'When nobody answers in time' }), 'option2');
    const rows = () => within(form).getAllByTestId('question-option');
    // The answer that counts follows its key, and goes with it.
    fireEvent.change(within(rows()[1] as HTMLElement).getByRole('textbox', { name: 'Key' }), {
      target: { value: 'later' },
    });
    let step = nodesOf(await saved(h, user)).at(-1);
    expect(step).toEqual({
      ...asked,
      kind: 'choose',
      options: [
        { key: 'option1', label: { default: '' } },
        { key: 'later', label: { default: '' } },
      ],
      default: 'later',
    });
    await user.click(within(form).getByRole('button', { name: named('Remove later') }));
    step = nodesOf(await saved(h, user)).at(-1);
    expect(step).toEqual({ ...asked, kind: 'choose', options: [{ key: 'option1', label: { default: '' } }] });
  });

  it('AUT-U-218 the steps with cameras: which cameras, who sees them, and the alarm a picture is put at', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    const place = 'Decide: yes or no (check): Yes';
    await addStep(user, place, 'showOnScreens');
    let form = await openStep(user, 'showOnScreens');
    expect(form.textContent).toContain('Choose who sees them.');
    await user.type(within(form).getByRole('searchbox'), 'Gua');
    await user.click(await within(form).findByRole('button', { name: /Guards/ }));
    expectNoUntranslatedText(form);
    const shown = nodesOf(await saved(h, user)).at(-1);
    expect(shown).toMatchObject({ camerasOf: '{{trigger.device}}', duration: 'PT5M' });
    expect(Object.keys(shown?.['to'] as object)).toEqual(['groups']);

    // By name: never both, and at most four.
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Which cameras' }), 'named');
    expect(form.textContent).toContain('Choose at least one camera.');
    await user.type(within(form).getByRole('textbox', { name: named('Cameras (at most 4)') }), 'cam');
    await user.click(await within(form).findByRole('button', { name: 'Camera 1' }));
    const step = nodesOf(await saved(h, user)).at(-1);
    expect(step?.['cameras']).toHaveLength(1);
    expect(step).not.toHaveProperty('camerasOf');

    // The run knows the alarm that a step before raised.
    await addStep(user, place, 'snapshot');
    form = await openStep(user, 'snapshot');
    const alarm = within(form).getByRole('combobox', { name: 'Put the pictures also at' });
    await user.selectOptions(alarm, within(alarm).getByRole('option', { name: named('The alarm of the step tell') }));
    expectNoUntranslatedText(form);
    expect(nodesOf(await saved(h, user)).at(-1)).toEqual({
      id: 'snapshot',
      type: 'snapshot',
      camerasOf: '{{trigger.device}}',
      alarm: '{{steps.tell.alarm}}',
    });

    await addStep(user, place, 'bookmark');
    form = await openStep(user, 'bookmark');
    fireEvent.change(within(form).getByRole('textbox', { name: 'Text of the bookmark' }), {
      target: { value: 'Here' },
    });
    expectNoUntranslatedText(form);
    expect(nodesOf(await saved(h, user)).at(-1)).toMatchObject({ camerasOf: '{{trigger.device}}', text: 'Here' });
  });

  it('AUT-U-195 starts another automation that is started by others, with the values it asks for', async () => {
    const lights: AutomationRecord = {
      ...daily,
      id: 'a3',
      document: {
        ...daily.document,
        key: 'lights',
        name: n('Lights'),
        trigger: {
          kind: 'called',
          parameters: [
            { name: 'level', type: 'int', required: true },
            { name: 'why', type: 'string', required: false },
          ],
        },
      },
    };
    const h = await render({ initialEntries: ['/config/automations/a1'], automations: [night, daily, lights] });
    const user = userEvent.setup();
    await openStep(user, 'tell');
    await addStep(user, 'Decide: yes or no (check): Yes', 'startAutomation');
    const form = await openStep(user, 'startAutomation');
    const which = within(form).getByRole('combobox', { name: 'Automation' });
    await within(which).findByRole('option', { name: 'Lights' });
    expect(within(which).queryByRole('option', { name: 'Daily round' })).toBeNull();
    await user.selectOptions(which, 'a3');
    fireEvent.change(within(form).getByRole('spinbutton', { name: 'level *' }), { target: { value: '7' } });
    fireEvent.change(within(form).getByRole('textbox', { name: 'why' }), { target: { value: '12' } });
    await user.selectOptions(within(form).getByRole('combobox', { name: 'The step is done when' }), 'finished');
    expectNoUntranslatedText(form);
    const step = { id: 'startAutomation', type: 'startAutomation', automationId: 'a3', await: 'finished' };
    expect(nodesOf(await saved(h, user)).at(-1)).toEqual({ ...step, parameters: { level: 7, why: '12' } });
    await user.click(within(form).getByRole('checkbox', { name: 'Write the values as text, to use placeholders' }));
    fireEvent.change(within(form).getByRole('textbox', { name: 'level *' }), { target: { value: '{{vars.count}}' } });
    expect(nodesOf(await saved(h, user)).at(-1)).toEqual({
      ...step,
      parameters: { level: '{{vars.count}}', why: '12' },
    });
  });

  it('AUT-U-196 a decision by a value has a way for each; one with steps is not taken out', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const place = 'Decide: yes or no (check): Yes';
    await openStep(user, 'tell');
    await addStep(user, place, 'switch');
    const form = await openStep(user, 'switch');
    fireEvent.input(await within(form).findByRole('textbox', { name: 'The value that decides' }), {
      target: { value: 'trigger.event' },
    });
    fireEvent.change(within(form).getByRole('textbox', { name: 'Value' }), { target: { value: 'red' } });
    await user.click(within(form).getByRole('button', { name: 'Add a value' }));
    const second = within(form).getAllByTestId('switch-case')[1] as HTMLElement;
    await user.selectOptions(within(second).getByRole('combobox', { name: 'Type' }), 'number');
    fireEvent.change(within(second).getByRole('spinbutton', { name: 'Value' }), { target: { value: '4' } });
    await addStep(user, 'Decide by a value (switch): "red"', 'wait');
    const content = await saved(h, user);
    expect(nodesOf(content).at(-2)).toEqual({
      id: 'switch',
      type: 'switch',
      value: 'trigger.event',
      cases: [
        { branch: 'case1', equals: 'red' },
        { branch: 'case2', equals: 4 },
      ],
    });
    expect(edgesOf(content)).toEqual(
      expect.arrayContaining(['switch.case1>wait', 'wait>done', 'switch.case2>done', 'switch.default>done']),
    );
    expect((within(form).getByRole('button', { name: named('Remove red') }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(within(form).getByRole('button', { name: named('Remove 4') }));
    expect(edgesOf(await saved(h, user))).not.toContain('switch.case2>done');
  });

  it('AUT-U-197 steps that hold others: made empty, filled inside, and removed only after a question', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const place = 'Decide: yes or no (check): Yes';
    await openStep(user, 'tell');
    await addStep(user, place, 'parallel');
    const form = await openStep(user, 'parallel');
    await user.selectOptions(within(form).getByRole('combobox', { name: 'It goes on when' }), 'any');
    const way = within(form).getByRole('region', { name: named('Several at the same time (parallel) way1') });
    await user.click(within(way).getByRole('button', { name: named('Add a step: Steps') }));
    expect((within(form).getByRole('button', { name: named('Remove way1') }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(within(form).getByRole('button', { name: named('Remove way2') }));
    await addStep(user, place, 'repeat');
    await addStep(user, place, 'try');
    await addStep(user, place, 'waitUntil');
    const until = await openStep(user, 'waitUntil');
    fireEvent.input(await within(until).findByRole('textbox', { name: 'Condition' }), {
      target: { value: 'vars.count == 1' },
    });
    const content = await saved(h, user);
    expect(nodesOf(content).slice(4)).toEqual([
      {
        id: 'parallel',
        type: 'parallel',
        join: 'any',
        branches: [
          {
            name: 'way1',
            nodes: [
              {
                id: 'command',
                type: 'command',
                target: { deviceId: '{{trigger.device}}' },
                command: '',
                await: 'completed',
              },
            ],
            edges: [],
          },
        ],
      },
      { id: 'repeat', type: 'repeat', count: 2, body: { nodes: [], edges: [] } },
      { id: 'try', type: 'try', body: { nodes: [], edges: [] } },
      { id: 'waitUntil', type: 'waitUntil', condition: 'vars.count == 1', timeout: 'PT1M' },
    ]);
    await user.click(screen.getByRole('button', { name: named('Remove: Several at the same time (parallel)') }));
    const dialog = await screen.findByRole('dialog');
    expect(
      within(dialog)
        .getAllByRole('listitem')
        .map((item) => plain(item.textContent)),
    ).toEqual(['Send a command (command)']);
  });

  it('AUT-U-198 the settings of a command: a choice, limits, one that may be left out, and what is not known', async () => {
    const opens = structuredClone(night);
    nodesOf(opens.document)[1] = {
      id: 'tell',
      type: 'command',
      target: { deviceId: '{{trigger.device}}' },
      command: 'doorMode.setMode',
      arguments: { mode: 'unlocked', later: { kept: true } },
    };
    const h = await render({ initialEntries: ['/config/automations/a1'], automations: [opens] });
    const user = userEvent.setup();
    const form = await openStep(user, 'tell');
    const field = async (name: string) => within(await within(form).findByTestId(`schema-field-${name}`));
    const mode = (await field('mode')).getByRole('combobox') as HTMLSelectElement;
    expect(mode.value).toBe('unlocked');
    await user.selectOptions(mode, 'lockedDown');
    expect(nodesOf(await saved(h, user))[1]?.['arguments']).toEqual({ mode: 'lockedDown', later: { kept: true } });
    // Nothing chosen is shown as nothing chosen, never as the first of the list.
    await user.selectOptions(mode, '');
    expect(nodesOf(await saved(h, user))[1]?.['arguments']).toEqual({ later: { kept: true } });

    await user.selectOptions(within(form).getByRole('combobox', { name: 'Command' }), 'openable.open');
    const duration = await field('duration');
    expect(nodesOf(await saved(h, user))[1]).not.toHaveProperty('arguments');
    expect(plain(form.textContent)).toMatch(/From .*1.* to .*(60|1)/);
    fireEvent.change(duration.getByRole('spinbutton'), { target: { value: '7' } });
    expect(nodesOf(await saved(h, user))[1]?.['arguments']).toEqual({ duration: 'PT7S' });

    await user.selectOptions(within(form).getByRole('combobox', { name: 'Command' }), 'lock.unlock');
    const seconds = (await field('seconds')).getByRole('spinbutton') as HTMLInputElement;
    expect([seconds.min, seconds.max]).toEqual(['1', '60']);
  });

  /** The drawing is loaded when it is opened. */
  async function draw(user: ReturnType<typeof userEvent.setup>) {
    await openStep(user, 'tell');
    await user.click(screen.getByRole('button', { name: 'Drawing' }));
    return within(await screen.findByTestId('drawing', undefined, { timeout: 5000 }));
  }
  const choose = async (drawing: Awaited<ReturnType<typeof draw>>, id: string) => {
    const node = await waitFor(() => {
      const found = document.querySelector(`.react-flow__node[data-id="${id}"]`);
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    fireEvent.click(node);
    return within(await drawing.findByTestId('drawing-step'));
  };

  it('AUT-U-204 the drawing: a step is changed, connected without a mouse, added and removed, and all is undone', async () => {
    const h = await render({ initialEntries: ['/config/automations/a1'] });
    const user = userEvent.setup();
    const drawing = await draw(user);
    expect(document.querySelectorAll('.react-flow__node')).toHaveLength(4);

    let panel = await choose(drawing, 'check');
    // The yes way can go anywhere but back to itself.
    const yes = panel.getByRole('combobox', { name: named('What follows: Yes') });
    expect(
      within(yes)
        .getAllByRole('option')
        .map((o) => (o as HTMLOptionElement).value),
    ).toEqual(['', 'tell', 'dream', 'done']);
    await user.selectOptions(yes, 'dream');
    expect(edgesOf(await saved(h, user))).toEqual(['check.else>dream', 'check.then>dream', 'dream>done', 'tell>done']);

    // Nothing leads to `tell` now: the drawing says so at once, and a list cannot show it.
    expect(drawing.getAllByRole('img', { name: 'Nothing leads to this step' })).toHaveLength(2);
    const loose = within(drawing.getByRole('region', { name: /^A run has one beginning/ }));
    await user.click(loose.getByRole('button', { name: named('Raise an alarm (tell)') }));
    expect(within(drawing.getByTestId('drawing-step')).getByText(named('Raise an alarm (tell)'))).toBeDefined();
    await user.click(screen.getByRole('button', { name: 'List' }));
    expect(screen.getByRole('note').textContent).toMatch(/cannot be shown as a list/);
    await user.click(screen.getByRole('button', { name: 'Drawing' }));
    await user.click(screen.getByRole('button', { name: 'Undo' }));

    panel = await choose(drawing, 'tell');
    await user.selectOptions(
      screen.getByRole('combobox', { name: named('Type of the new step: after Raise an alarm (tell)') }),
      'wait',
    );
    await user.click(screen.getByRole('button', { name: named('Add a step: after Raise an alarm (tell)') }));
    let content = await saved(h, user);
    expect(edgesOf(content)).toEqual(['check.else>dream', 'check.then>tell', 'dream>done', 'tell>wait', 'wait>done']);
    // What no version knows is still there, and nobody moved anything.
    expect(nodesOf(content).slice(0, 4)).toEqual(night.document['nodes']);
    expect(content['laterDocument']).toEqual(night.document['laterDocument']);

    await user.click(within(screen.getByTestId('drawing-step')).getByRole('button', { name: /^Remove/ }));
    content = await saved(h, user);
    expect(edgesOf(content)).toEqual(edgesOf(night.document));
    fireEvent.keyDown(document.querySelector('.react-flow') as Element, { key: 'z', ctrlKey: true });
    expect(await screen.findByText(/^Wait/, { selector: '.react-flow__node span' })).toBeDefined();
    h.unmount();
  });

  it('AUT-U-204 a step that holds others is opened, and removed only after a question', async () => {
    const holder = {
      ...night,
      document: {
        ...night.document,
        nodes: [
          { id: 'tell', type: 'raiseAlarm', text: 'x', priority: 200 },
          {
            id: 'ways',
            type: 'parallel',
            join: 'all',
            branches: [
              { name: 'lights', nodes: [{ id: 'rest', type: 'wait', duration: 'PT5S' }], edges: [] },
              { name: 'doors', nodes: [], edges: [] },
            ],
          },
        ],
        edges: [{ from: 'tell', to: 'ways' }],
      },
    };
    const h = await render({ initialEntries: ['/config/automations/a1'], automations: [holder] });
    const user = userEvent.setup();
    const drawing = await draw(user);
    let panel = await choose(drawing, 'ways');
    await user.click(panel.getByRole('button', { name: named('Open the steps of lights') }));
    expect(document.querySelectorAll('.react-flow__node')).toHaveLength(1);
    await user.click(screen.getByRole('button', { name: named('Add a step: not connected yet') }));
    await user.click(drawing.getByRole('button', { name: 'All steps' }));
    const content = await saved(h, user);
    expect((nodesOf(content)[1]?.['branches'] as { nodes: { id: string }[] }[])[0]?.nodes.map((s) => s.id)).toEqual([
      'rest',
      'command',
    ]);
    panel = await choose(drawing, 'ways');
    await user.click(panel.getByRole('button', { name: /^Remove: .*ways/ }));
    const question = within(await screen.findByRole('dialog'));
    expect(question.getAllByRole('listitem')).toHaveLength(2);
    await user.click(question.getByRole('button', { name: 'Remove all' }));
    expect(nodesOf(await saved(h, user)).map((s) => s['id'])).toEqual(['tell']);
    h.unmount();
  });

  it('AUT-U-204 problems of the draft stand at their step and lead there', async () => {
    const entry = { ...entryOf('a1'), ref: { type: 'automations.automation', id: 'a1' } };
    const problem = problemOf(undefined, '/nodes/2/type', 'error', 'aut.identity.missing_rights', {
      object: entry.ref,
      args: { identity: 'Robot', permission: 'alarms.view', count: 2 },
    });
    const h = await render({
      initialEntries: ['/config/automations/a1'],
      draft: draftOf({ entries: [entry], problems: [problem] }),
    });
    const user = userEvent.setup();
    const drawing = await draw(user);
    expect(await drawing.findByRole('img', { name: '1 problem' })).toBeDefined();
    await user.click(drawing.getByRole('button', { name: named('somethingNew (dream)') }));
    expect(within(drawing.getByTestId('drawing-step')).getByTestId('field-problems')).toBeDefined();
    expectNoUntranslatedText(screen.getByTestId('drawing'));
    h.unmount();
  });
});

describe('the test panel', () => {
  const forced: AutomationRecord = { id: 'a3', version: 2, canRun: true, document: { ...real.document } };
  const event = real.events.items[0] as { id: string };
  const open = async (
    answer: (body: Record<string, unknown>) => unknown,
    options: Parameters<typeof render>[0] = {},
  ) => {
    const bodies: Record<string, unknown>[] = [];
    const h = await render({
      initialEntries: ['/config/automations/a3'],
      automations: [forced],
      ...options,
      routes: {
        'GET /api/v1/events': () => real.events,
        'POST /api/v1/automations/{id}/test': ({ body }) => {
          bodies.push(body as Record<string, unknown>);
          return answer(body as Record<string, unknown>) as object;
        },
        ...options.routes,
      },
    });
    const panel = within(await screen.findByTestId('automation-test'));
    return { h, bodies, panel, user: userEvent.setup() };
  };
  const result = () => screen.getByTestId('test-result');

  it('AUT-U-071 starts a test with an event of the past, and shows what would have happened', async () => {
    const asked: URLSearchParams[] = [];
    const { h, bodies, panel, user } = await open(() => real.quiet, {
      routes: {
        'GET /api/v1/events': ({ url }) => {
          asked.push(url.searchParams);
          return real.events;
        },
      },
    });
    const start = panel.getByRole('combobox', { name: 'Start it with' });
    const option = await within(start).findByRole('option', { name: /Door 0001/ });
    expect(asked[0]?.get('kind')).toBe('doorPosition.forced');
    expect(Date.parse(asked[0]?.get('to') ?? '') - Date.parse(asked[0]?.get('from') ?? '')).toBe(7 * 86_400_000);
    await user.selectOptions(start, option);
    // The event gives the device and the values: nothing else is asked.
    expect(panel.queryByRole('group', { name: /Device that starts it/ })).toBeNull();
    await user.click(panel.getByRole('button', { name: 'Test' }));
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('Would raise the alarm “Door 0001 forced”.');
    });
    expect(bodies).toEqual([{ document: real.document, steps: {}, sampleRecordId: event.id }]);
    expect(h.stored).toHaveLength(0);
    expectNoUntranslatedText(screen.getByTestId('automation-test'));
  });

  it('AUT-U-072 the values by hand are sent by their type, and what each step gives', async () => {
    const document = {
      ...real.document,
      trigger: {
        kind: 'manual',
        parameters: [
          { name: 'floor', type: 'int', required: true },
          { name: 'loud', type: 'bool' },
          { name: 'note', type: 'string' },
        ],
      },
    };
    const { bodies, panel, user } = await open(() => real.locked, {
      automations: [{ ...forced, document }],
    });
    await user.type(await panel.findByRole('spinbutton', { name: 'floor *' }), '3');
    await user.selectOptions(panel.getByRole('combobox', { name: 'loud' }), 'true');
    await user.click(panel.getByText('What if a step gives something else?'));
    const what = (name: string) => panel.getByRole('combobox', { name: named(name) });
    await user.selectOptions(what('Ask an operator (ask)'), 'Somebody answers yes');
    await user.selectOptions(what('Send a command (lock)'), 'Takes too long');
    await user.click(panel.getByRole('button', { name: 'Test' }));
    await waitFor(() => {
      expect(bodies).toHaveLength(1);
    });
    expect(bodies[0]?.['trigger']).toEqual({ parameters: { floor: 3, loud: true } });
    expect(bodies[0]?.['steps']).toEqual({
      ask: { outcome: 'succeeded', answer: 'yes' },
      lock: { outcome: 'timedOut' },
    });
  });

  it('AUT-U-072 a step that starts another automation can take too long only when it waits for its end', async () => {
    const nodes = ['started', 'finished'].map((wait) => ({
      id: wait,
      type: 'startAutomation',
      automationId: 'a1',
      await: wait,
    }));
    const { bodies, panel, user } = await open(() => real.quiet, {
      automations: [{ ...forced, document: { ...real.document, nodes, edges: [{ from: 'started', to: 'finished' }] } }],
    });
    await user.click(await panel.findByText('What if a step gives something else?'));
    const choices = (id: string) =>
      within(panel.getByRole('combobox', { name: (name) => name.includes(`(${id})`) }))
        .getAllByRole('option')
        .map((option) => option.textContent);
    expect(choices('started')).toEqual(['Works', 'Fails']);
    expect(choices('finished')).toEqual(['Works', 'Fails', 'Takes too long']);
    await user.selectOptions(panel.getByRole('combobox', { name: /\(finished\)/ }), 'Takes too long');
    await user.click(panel.getByRole('button', { name: 'Test' }));
    await waitFor(() => {
      expect(bodies[0]?.['steps']).toEqual({ finished: { outcome: 'timedOut' } });
    });
  });

  it('AUT-U-072 a time by hand is one of the zone of the user, as the events beside it', async () => {
    const written = {
      ...real.document,
      nodes: [{ id: 'done', type: 'end', message: 'At {{trigger.time}}' }],
      edges: [],
    };
    // Neither the zone of this machine nor UTC, whatever the machine has.
    const here = Intl.DateTimeFormat().resolvedOptions().timeZone;
    const [zone, moment] =
      here === 'Asia/Tokyo'
        ? ['America/New_York', '2026-02-01T04:30:00.000Z']
        : ['Asia/Tokyo', '2026-01-31T14:30:00.000Z'];
    const { bodies, panel, user } = await open(() => real.quiet, {
      automations: [{ ...forced, document: written }],
      timeZone: zone,
    });
    const time = await panel.findByLabelText('time');
    expect(panel.getByText(zone)).toBeDefined();
    fireEvent.change(time, { target: { value: '2026-01-31T23:30' } });
    await user.click(panel.getByRole('button', { name: 'Test' }));
    await waitFor(() => {
      expect(bodies).toHaveLength(1);
    });
    expect(bodies[0]?.['trigger']).toEqual({ time: moment });
  });

  it('AUT-U-071 events that cannot be read are not said to be none', async () => {
    const none = 'In the last 7 days no event that you may see could have started it.';
    let shown = await open(() => real.quiet, {
      routes: { 'GET /api/v1/events': () => problem(403, 'common.forbidden') },
    });
    expect(await shown.panel.findByText(/^The events of the past cannot be read: ./)).toBeDefined();
    expect(shown.panel.queryByText((text) => plain(text) === none)).toBeNull();
    // A test by hand is still there.
    expect(shown.panel.getByRole<HTMLButtonElement>('button', { name: 'Test' }).disabled).toBe(false);
    shown.h.unmount();

    shown = await open(() => real.quiet, { routes: { 'GET /api/v1/events': () => ({ items: [], nextCursor: null }) } });
    expect(await shown.panel.findByText((text) => plain(text) === none)).toBeDefined();
  });

  it('AUT-U-073 the result: steps with their time, way and effect, how it ended, and what was supposed', async () => {
    let answer: unknown = real.locked;
    const { panel, user } = await open(() => answer);
    const test = panel.getByRole('button', { name: 'Test' });
    await user.click(test);
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('Message: Seen to');
    });
    const steps = within(within(result()).getByRole('list', { name: 'What the test did' })).getAllByRole('listitem');
    expect(steps).toHaveLength(real.locked.run.steps.length);
    expect(plain(steps[1]?.textContent)).toContain('after 1 min');
    expect(plain(steps[3]?.textContent)).toContain('Yes');
    expect(plain(steps[4]?.textContent)).toMatch(/lockedDown.* to 1 device: Door 0001\./);
    const supposed = plain(within(result()).getByRole('region', { name: 'What the test supposed' }).textContent);
    expect(supposed).toContain('(lock)');
    expect(supposed).toContain('The devices stay as they are now.');

    answer = real.failed;
    await user.click(test);
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('Failed after 1 min');
    });
    expect(plain(result().textContent)).not.toContain('Seen to');
    expectNoUntranslatedText(result());
  });

  it('AUT-U-219 the test says which cameras, for how long, and which it may not use', async () => {
    let answer: unknown = real.films;
    const { panel, user } = await open(() => answer);
    const run = async () => {
      await user.click(await panel.findByRole('button', { name: 'Test' }));
    };
    await run();
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('Would take a picture with 2 cameras: Camera 0001, Camera 0002.');
    });
    expect(plain(result().textContent)).toContain(
      'Would show 1 camera (Camera 0001) for 5 min with “Look at the gate”.',
    );

    const [shot, ...rest] = real.films.run.steps;
    const [one, two] = shot?.effects[0]?.devices ?? [];
    const effect = {
      ...shot?.effects[0],
      deviceCount: 1,
      refusedCount: 1,
      devices: [one, { ...two, refuses: true }],
    };
    answer = { ...real.films, run: { ...real.films.run, steps: [{ ...shot, effects: [effect] }, ...rest] } };
    await run();
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('1 camera it may not use, or that is not there: Camera 0002.');
    });
    expectNoUntranslatedText(result());
  });

  it('AUT-U-074 the list and the drawing show the steps and the ways of the test', async () => {
    const { panel, user } = await open(() => real.quiet);
    await user.click(panel.getByRole('button', { name: 'Test' }));
    const mark = (at: HTMLElement) => within(at).queryByRole('img', { name: /^Test: step/ });
    await waitFor(() => {
      expect(plain(mark(screen.getByTestId('step-check'))?.getAttribute('aria-label'))).toBe('Test: step 4, done');
    });
    expect(mark(screen.getByTestId('step-lock'))).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Drawing' }));
    const drawing = await screen.findByTestId('drawing', undefined, { timeout: 5000 });
    await waitFor(() => {
      expect(within(drawing).getAllByRole('img', { name: /^Test: step/ })).toHaveLength(real.quiet.run.steps.length);
    });
  });

  it('AUT-U-075 not without the right to edit; problems and refused values are said; a change makes it old', async () => {
    const reader = await render({
      initialEntries: ['/config/automations/a3'],
      automations: [forced],
      permissions: ['config.registry.view', 'config.automations.view'],
    });
    await screen.findByTestId('automation-identity');
    expect(screen.queryByTestId('automation-test')).toBeNull();
    reader.unmount();

    let answer: () => unknown = () => real.wrong;
    const { h, panel, user } = await open(() => answer());
    const test = panel.getByRole('button', { name: 'Test' });
    await user.click(test);
    await waitFor(() => {
      expect(plain(result().textContent)).toMatch(/It cannot run like this:.*\(lock\)/);
    });
    answer = () =>
      new Response(JSON.stringify(real.refused), {
        status: 400,
        headers: { 'content-type': 'application/problem+json' },
      });
    await user.click(test);
    await panel.findByRole('alert');
    // Said at the device, and the old result is gone.
    expect(panel.getByTestId('field-problems')).toBeDefined();
    expect(result().textContent).toBe('');

    answer = () => real.quiet;
    await user.click(test);
    await waitFor(() => {
      expect(result().textContent).not.toBe('');
    });
    expect(plain(result().textContent)).not.toContain('was changed after this test');
    await user.click(screen.getByRole('checkbox', { name: 'Switched on' }));
    await waitFor(() => {
      expect(plain(result().textContent)).toContain('The automation was changed after this test.');
    });
    expect(within(screen.getByTestId('step-check')).queryByRole('img', { name: /^Test: step/ })).toBeNull();
    expect(h.stored).toHaveLength(0);
  });
});

// The templates as the service has them; it says of each question whether it can stay empty.
const templates = [lockdown, fireDoors, doorForced, eveningArming, carParkFull].map((template) => ({
  ...template,
  asks: template.asks.map((ask) => ({ optional: false, ...ask })),
})) as unknown as AutomationTemplate[];

describe('the templates', () => {
  const answer = (ask: AutomationTemplate['asks'][number]): unknown =>
    ask.default ??
    {
      location: 'bldg',
      devices: ['d1'],
      people: { groups: ['g1'] },
      audience: { users: ['u1'] },
      number: 80,
      yesNo: true,
    }[ask.kind as 'location'];
  const wizard = async (name: string, options: Parameters<typeof render>[0] = {}) => {
    const checked: Record<string, unknown>[] = [];
    const h = await render({
      initialEntries: ['/config/automations/templates'],
      ...options,
      routes: {
        'GET /api/v1/automation-templates': () => templates,
        'GET /api/v1/user-groups': () => ({ items: [{ id: 'g1', name: 'Guards' }], nextCursor: null }),
        'POST /api/v1/automations/{id}/test': ({ body }) => {
          checked.push(body as Record<string, unknown>);
          return { problems: [], run: null };
        },
        ...options.routes,
      },
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: named(`Use this template: ${name}`) }));
    return { h, checked, user, form: within(screen.getByTestId('template-form')) };
  };

  it('AUT-U-077 fills every gap, in the language of the person, and nothing when an answer is missing', () => {
    expect(templates).toHaveLength(5);
    const both = { contacts: new Set(['binaryValue', 'zoneInput']) };
    for (const template of templates) {
      const answers = { ...Object.fromEntries(template.asks.map((ask) => [ask.name, answer(ask)])), identity: 'robot' };
      expect(missingAnswers(template, answers)).toEqual([]);
      const written = JSON.stringify(fillTemplate(template, answers, both, 'fr'));
      expect(written).not.toMatch(/\$\{|\$text/);
      for (const ask of template.asks) {
        const without = { ...answers, [ask.name]: undefined };
        if (ask.optional) {
          expect(fillTemplate(template, without, both, 'en')).not.toHaveProperty(ask.name);
        } else {
          expect(missingAnswers(template, without)).toEqual([ask]);
          expect(() => fillTemplate(template, without, both, 'en')).toThrow('no answer');
        }
      }
    }
    // The condition follows what the chosen contacts can do; with both kinds each part asks first.
    const fire = templates[1] as AutomationTemplate;
    const given = { ...Object.fromEntries(fire.asks.map((ask) => [ask.name, answer(ask)])), identity: 'robot' };
    const condition = (...kinds: string[]) =>
      (fillTemplate(fire, given, { contacts: new Set(kinds) }, 'en')['trigger'] as Record<string, unknown>)[
        'condition'
      ];
    expect(condition('zoneInput', 'tamper')).toBe("device.zoneInput.state == 'active'");
    expect(condition('binaryValue')).toBe('device.binaryValue.value == true');
    expect(condition('zoneInput', 'binaryValue')).toBe(
      "(has(device.binaryValue) && device.binaryValue.value == true) || (has(device.zoneInput) && device.zoneInput.state == 'active')",
    );
    expect(() => condition('tamper')).toThrow('no condition');
    const first = templates[0] as AutomationTemplate;
    expect(missingAnswers(first, { location: 'bldg', confirmers: { groups: [] }, people: {} })).toHaveLength(2);
    const park = templates.find((template) => template.key === 'car-park-full') as AutomationTemplate;
    const count = { counters: ['d1'], people: { users: ['u1'] } };
    expect(missingAnswers(park, { ...count, places: 0 }).map((ask) => ask.name)).toEqual(['places']);
    expect(fillTemplate(park, { ...count, places: 120, identity: 'robot' }, {}, 'en')['trigger']).toMatchObject({
      condition: 'device.measurement.value >= 120',
    });
  });

  it('AUT-U-223 what hangs on an answer is in the automation only with it, and is asked for only then', async () => {
    const filled = (key: string, change: Record<string, unknown>) => {
      const template = templates.find((one) => one.key === key) as AutomationTemplate;
      const given = Object.fromEntries(template.asks.map((ask) => [ask.name, answer(ask)]));
      const answers = { ...given, identity: 'robot', ...change };
      const document = fillTemplate(template, answers, { contacts: new Set(['zoneInput']) }, 'en');
      const [both] = document['nodes'] as { branches: { name: string }[] }[];
      expect(JSON.stringify(document)).not.toContain('$if');
      return { ways: both?.branches.map((way) => way.name), missing: missingAnswers(template, answers) };
    };
    expect(filled('fire-doors', {})).toEqual({ ways: ['doors', 'people', 'screens'], missing: [] });
    expect(filled('fire-doors', { cameras: [], watchers: undefined })).toEqual({
      ways: ['doors', 'people'],
      missing: [],
    });
    expect(() => filled('fire-doors', { watchers: undefined })).toThrow('no answer to watchers');
    expect(filled('door-forced', {}).ways).toEqual(['picture', 'message', 'guard']);
    expect(filled('door-forced', { picture: false })).toEqual({ ways: ['message', 'guard'], missing: [] });

    const { user, form } = await wizard('Fire: open the doors');
    expect(form.queryByTestId('ask-watchers')).toBeNull();
    await user.type(form.getByRole('textbox', { name: 'Cameras to show on screens' }), 'cam');
    await user.click(await form.findByRole('button', { name: 'Camera 1' }));
    expect(form.getByTestId('ask-watchers')).toBeDefined();
    expect(plain(screen.getByTestId('template-form').textContent)).toMatch(/Still to answer.*Who sees the cameras/i);
  });

  it('AUT-U-077 the fire template asks whether it protects lives, and makes an automation that is switched off', async () => {
    const { h, checked, user, form } = await wizard('Fire: open the doors', {
      routes: { 'GET /api/v1/types/{id}/versions/{version}': () => ({ ...lockType, capabilities: { zoneInput: {} } }) },
    });
    const page = screen.getByTestId('template-form');
    expect(plain(page.textContent)).toContain('does not replace the wired release');
    expect(plain(page.textContent)).toContain('a lockdown that is confirmed after a fire');
    const check = form.getByRole<HTMLButtonElement>('button', { name: 'Check' });
    expect(check.disabled).toBe(true);

    await user.selectOptions(
      await form.findByRole('combobox', { name: 'Script user *' }),
      await form.findByRole('option', { name: 'Robot' }),
    );
    await user.type(form.getByRole('textbox', { name: /^Fire contacts/ }), 'cam');
    await user.click(await form.findByRole('button', { name: 'Camera 1' }));
    await user.selectOptions(form.getByRole('combobox', { name: /^Building or area/ }), 'bldg');
    await user.type(within(form.getByTestId('ask-people')).getByRole('searchbox'), 'Gua');
    await user.click(await form.findByRole('button', { name: /Guards/ }));
    // Neither answer is there at the start, and without one nothing is made.
    expect(form.getAllByRole<HTMLInputElement>('radio').map((radio) => radio.checked)).toEqual([false, false]);
    expect(check.disabled).toBe(true);
    expectNoUntranslatedText(page);
    await user.click(form.getByRole('radio', { name: 'Yes' }));
    expect(check.disabled).toBe(false);
    const search = h.server.requests.filter((r) => r.url.pathname === '/api/v1/devices').at(-1);
    expect(search?.url.searchParams.get('capability')).toBe('binaryValue,zoneInput');

    await user.click(check);
    expect(await form.findByText(/^Nothing stands against it/)).toBeDefined();
    expect(h.stored).toHaveLength(0);
    await user.click(form.getByRole('button', { name: 'Make the automation' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    expect(sent(h).operation).toBe('create');
    expect(sent(h).content).toEqual(checked[0]?.['document']);
    expect(sent(h).content).toMatchObject({
      key: 'fire-doors',
      trigger: { condition: "device.zoneInput.state == 'active'", scope: { devices: ['d1'] } },
      name: { default: 'Fire: open the doors' },
      enabled: false,
      safety: true,
      identity: 'robot',
      location: 'bldg',
    });
  });

  it('AUT-U-078 a script user without the right is named before anything is made; answers can be changed', async () => {
    const problem = {
      severity: 'error',
      code: 'aut.identity.missing_rights',
      args: { identity: 'Robot', permission: 'commands.doorMode.setMode', count: 3 },
      path: '/nodes/3/command',
    };
    const tooMany = {
      severity: 'error',
      code: 'commands.group.too_large',
      args: { max: 5000, count: 5001 },
      path: '/nodes/3/target',
    };
    const { h, user, form } = await wizard('Lock down a building', {
      automations: [{ ...daily, document: { ...daily.document, key: 'lockdown' } }],
      routes: { 'POST /api/v1/automations/{id}/test': () => ({ problems: [problem, tooMany], run: null }) },
    });
    await user.selectOptions(
      await form.findByRole('combobox', { name: 'Script user *' }),
      await form.findByRole('option', { name: 'Robot' }),
    );
    await user.selectOptions(form.getByRole('combobox', { name: /^Building or area/ }), 'bldg');
    for (const list of ['ask-confirmers', 'ask-people']) {
      await user.type(within(form.getByTestId(list)).getByRole('searchbox'), 'Gua');
      await user.click(await within(form.getByTestId(list)).findByRole('button', { name: /Guards/ }));
    }
    await user.click(form.getByRole('button', { name: 'Check' }));
    const said = await form.findByTestId('template-check');
    await waitFor(() => {
      expect(plain(said.textContent)).toMatch(
        /not be switched on and published like this:.*\(lock\).*Robot.*commands\.doorMode\.setMode/,
      );
    });
    expect(plain(said.textContent)).toMatch(
      /\(lock\): A group command can target at most 5,?000 devices \(5,?001 selected\)/,
    );
    await user.click(form.getByRole('button', { name: 'Change the answers' }));
    expect(form.getByRole<HTMLSelectElement>('combobox', { name: 'Script user *' }).value).toBe('robot');
    await user.click(form.getByRole('button', { name: 'Check' }));
    await user.click(await form.findByRole('button', { name: 'Make the automation' }));
    await waitFor(() => {
      expect(h.stored).toHaveLength(1);
    });
    // Another automation has the key already.
    expect(sent(h).content['key']).toBe('lockdown-2');
  });

  it('AUT-U-078 when only the start of the check is refused, the document is in order; without the right there is nothing', async () => {
    const refused = () =>
      problem(400, 'common.validation.failed', {
        errors: [{ path: '/trigger/device', code: 'common.value.required', args: {} }],
      } as never);
    const { h, user, form } = await wizard('Door forced: tell the guard', {
      routes: { 'POST /api/v1/automations/{id}/test': refused },
    });
    await user.selectOptions(
      await form.findByRole('combobox', { name: 'Script user *' }),
      await form.findByRole('option', { name: 'Robot' }),
    );
    await user.selectOptions(form.getByRole('combobox', { name: /^Building or area/ }), 'bldg');
    for (const list of ['ask-guards', 'ask-people']) {
      await user.type(within(form.getByTestId(list)).getByRole('searchbox'), 'Gua');
      await user.click(await within(form.getByTestId(list)).findByRole('button', { name: /Guards/ }));
    }
    await user.click(form.getByRole('radio', { name: 'No' }));
    await user.click(form.getByRole('button', { name: 'Check' }));
    expect(await form.findByText(/^Nothing stands against it/)).toBeDefined();
    h.unmount();

    await render({
      initialEntries: ['/config/automations/templates'],
      permissions: ['config.registry.view', 'config.automations.view'],
    });
    await screen.findByRole('alert');
    expect(screen.queryByTestId('templates')).toBeNull();
  });
});
