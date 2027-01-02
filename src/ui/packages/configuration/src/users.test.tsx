import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { problem } from '@watchpoint/operation/testing';
import { getI18n } from '@watchpoint/i18n';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { GrantRecord } from './users/usersApi.ts';
import { grant, permission, permissionsData, renderUsers } from './test-support/users.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const named = (text: string) => (name: string) => plain(name) === text;

afterEach(() => {
  vi.restoreAllMocks();
});

const putBodies = (h: Awaited<ReturnType<typeof renderUsers>>) =>
  h.server.requests
    .filter((r) => r.method === 'PUT' && r.url.pathname.endsWith('/grants'))
    .map((r) => (r.body as { grants: GrantRecord[] }).grants);

describe('rights editor', () => {
  it('UIF-U-096 rights editor groups grants by family with source links', async () => {
    await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      grants: {
        u2: [
          grant('a', 'alarms.acknowledge', {
            scope: { everything: false, locations: ['bldg'] },
            constraints: { requireReason: true },
            sourceJson: JSON.stringify({
              kind: 'copiedFrom',
              sourceUser: 'tpl',
              operationId: 'op-7',
              at: '2026-12-10T00:00:00Z',
              sourceWasTemplate: true,
            }),
          }),
          grant('b', 'operate.devices.view'),
          grant('c', 'admin.audit.view', { schedule: 'office-hours' }),
        ],
      },
    });
    const editor = await screen.findByTestId('rights-editor');
    const acknowledge = await within(editor).findByTestId('grant-alarms.acknowledge');
    const families = [...editor.querySelectorAll('details')].map((d) => d.getAttribute('data-family'));
    expect(families).toEqual(['administration', 'operation.alarms', 'operation.devices']);
    expect(within(editor).getByText('Alarms').closest('details')?.contains(acknowledge)).toBe(true);
    expect(plain(within(acknowledge).getByTestId('grant-scope').textContent)).toBe('Locations: Campus › Building A');
    expect(within(acknowledge).getByText('Reason required')).toBeTruthy();
    const source = within(acknowledge).getByTestId('grant-source');
    await waitFor(() => {
      expect(plain(source.textContent)).toBe('Copied from Operator template');
    });
    expect(source.closest('a')?.getAttribute('href')).toBe('/config/rights-copy?tab=history&operation=op-7');
    expect(
      plain(within(screen.getByTestId('grant-operate.devices.view')).getByTestId('grant-source').textContent),
    ).toBe('Manual');
    expect(plain(within(screen.getByTestId('grant-admin.audit.view')).getByText(/Calendar/).textContent)).toBe(
      'Calendar office-hours',
    );
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-097 grant dialog permission tree with sensitive warnings', async () => {
    await renderUsers({ initialEntries: ['/config/users/u2?tab=rights'] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const dialog = await screen.findByTestId('grant-dialog');
    const tree = within(dialog).getByRole('tree');
    for (const family of ['Devices', 'Alarms', 'Configuration', 'Administration']) {
      expect(within(tree).getByRole('treeitem', { name: family })).toBeTruthy();
    }
    expect(within(tree).getByText('See the audit trail.')).toBeTruthy();
    expect(within(tree).getByTestId('sensitive-config.rights.edit').textContent).toBe('Sensitive');
    expect(within(tree).queryByTestId('sensitive-admin.audit.view')).toBeNull();
    expect(within(dialog).queryByTestId('sensitive-warning')).toBeNull();
    expect((within(dialog).getByRole('button', { name: 'Apply' }) as HTMLButtonElement).disabled).toBe(true);
    await user.click(within(tree).getByRole('radio', { name: /Edit rights/ }));
    expect(within(dialog).getByTestId('sensitive-warning').textContent).toContain('sensitive');
    await user.click(within(tree).getByRole('radio', { name: /View audit trail/ }));
    expect(within(dialog).queryByTestId('sensitive-warning')).toBeNull();
    expectNoUntranslatedText(dialog);
  });

  it('UIF-U-248 a permission of a command has the name of the command, the code where no type names it', async () => {
    await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      permissionsData: [
        ...permissionsData,
        permission('commands.lockable.unlock', 'operation.commands', 'Devices'),
        permission('commands.acme.spin', 'operation.commands', 'Devices'),
      ],
      grants: { u2: [grant('g1', 'commands.lockable.unlock')] },
    });
    getI18n().addResourceBundle(
      'en',
      'types',
      { capabilities: { lockable: { commands: { unlock: { name: 'Unlock the door' } } } } },
      true,
      true,
    );
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const tree = within(await screen.findByTestId('grant-dialog')).getByRole('tree');
    expect(within(tree).getByRole('radio', { name: /Unlock the door/ })).toBeTruthy();
    expect(within(tree).getByRole('radio', { name: /commands\.acme\.spin/ })).toBeTruthy();
    expect(within(tree).queryByText('commands.lockable.unlock')).toBeNull();
    await user.keyboard('{Escape}');
    expect(screen.getAllByText('Unlock the door').length).toBeGreaterThan(0);
  });

  it('UIF-U-261 a command of a capability with dots in its id has its name too', async () => {
    await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      permissionsData: [
        ...permissionsData,
        permission('commands.net.interface.enable', 'operation.commands', 'Devices'),
      ],
    });
    getI18n().addResourceBundle(
      'en',
      'types',
      { capabilities: { net: { interface: { commands: { enable: { name: 'Enable the port' } } } } } },
      true,
      true,
    );
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const tree = within(await screen.findByTestId('grant-dialog')).getByRole('tree');
    expect(within(tree).getByRole('radio', { name: /Enable the port/ })).toBeTruthy();
  });

  it('UIF-U-098 grant dialog scope kinds restricted by permission', async () => {
    const h = await renderUsers({ initialEntries: ['/config/users/u2?tab=rights'] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const dialog = await screen.findByTestId('grant-dialog');
    const tree = within(dialog).getByRole('tree');
    const scopeLabels = () =>
      [...within(dialog).getByTestId('scope-fields').querySelectorAll('label')].map((l) => plain(l.textContent).trim());

    await user.click(within(tree).getByRole('radio', { name: /View audit trail/ }));
    expect(within(dialog).queryByTestId('scope-fields')).toBeNull();
    expect(within(dialog).getByText('This permission applies to the whole system.')).toBeTruthy();

    await user.click(within(tree).getByRole('radio', { name: /Edit site configuration/ }));
    await user.click(within(dialog).getByRole('checkbox', { name: 'Everything' }));
    expect(scopeLabels()).toEqual(['Everything', 'Locations', 'Sites']);

    await user.click(within(tree).getByRole('radio', { name: /View devices/ }));
    expect(scopeLabels()).toEqual([
      'Everything',
      'Locations',
      'Sites',
      'Servers',
      'Devices',
      'Categories',
      'Device types',
      'With any of these tags',
      'Except with these tags',
    ]);
    await user.selectOptions(within(dialog).getByRole('listbox', { name: 'Locations' }), 'bldg');
    await user.selectOptions(within(dialog).getByRole('listbox', { name: 'With any of these tags' }), 't-cam');
    await user.click(within(dialog).getByRole('button', { name: 'Apply' }));
    await waitFor(() => {
      expect(putBodies(h).at(-1)).toEqual([
        expect.objectContaining({
          permission: 'operate.devices.view',
          scope: { everything: false, locations: ['bldg'], tagsAny: ['t-cam'] },
          constraints: null,
        }),
      ]);
    });
    expect(plain((await screen.findByTestId('grant-operate.devices.view')).textContent)).toContain(
      'Locations: Campus › Building A; With any of these tags: Camera',
    );
  });

  it('UIF-U-099 grant dialog constraints allowed by definition', async () => {
    const h = await renderUsers({ initialEntries: ['/config/users/u2?tab=rights'] });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const dialog = await screen.findByTestId('grant-dialog');
    const tree = within(dialog).getByRole('tree');
    await user.click(within(tree).getByRole('radio', { name: /View devices/ }));
    expect(within(dialog).queryByTestId('constraint-fields')).toBeNull();

    await user.click(within(tree).getByRole('radio', { name: /Acknowledge/ }));
    const constraints = within(dialog).getByTestId('constraint-fields');
    expect(within(constraints).getByRole('checkbox', { name: 'Reason required' })).toBeTruthy();
    expect(within(constraints).getByRole('spinbutton', { name: 'Maximum duration (seconds)' })).toBeTruthy();
    expect(within(constraints).getByRole('checkbox', { name: 'Desktop' })).toBeTruthy();
    expect(within(constraints).queryByRole('checkbox', { name: 'Second person required' })).toBeNull();
    expect(within(constraints).queryByRole('spinbutton', { name: 'Lowest priority' })).toBeNull();

    await user.click(within(constraints).getByRole('checkbox', { name: 'Reason required' }));
    await user.type(within(constraints).getByRole('spinbutton', { name: 'Maximum duration (seconds)' }), '600');
    await user.click(within(constraints).getByRole('checkbox', { name: 'Desktop' }));
    await user.click(within(dialog).getByRole('button', { name: 'Apply' }));
    await waitFor(() => {
      expect(putBodies(h).at(-1)?.[0]?.constraints).toEqual({
        requireReason: true,
        maxDurationSeconds: 600,
        clientKinds: ['desktop'],
      });
    });
    const row = await screen.findByTestId('grant-alarms.acknowledge');
    expect(within(row).getByText('At most 600 s')).toBeTruthy();
  });

  it('UIF-U-100 escalation denied shown on grant', async () => {
    await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      grants: { u2: [grant('b', 'operate.devices.view')] },
      routes: {
        'PUT /api/v1/users/{id}/grants': () =>
          problem(403, 'rights.escalation.denied', { args: { permission: 'config.rights.edit', reason: 'not_held' } }),
      },
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a permission' }));
    const dialog = await screen.findByTestId('grant-dialog');
    await user.click(within(within(dialog).getByRole('tree')).getByRole('radio', { name: /Edit rights/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Apply' }));
    const row = await screen.findByTestId('grant-config.rights.edit');
    const error = await within(row).findByTestId('escalation-error');
    expect(plain(error.textContent)).toBe('You cannot grant the permission config.rights.edit (not_held).');
    expect(within(screen.getByTestId('grant-operate.devices.view')).queryByTestId('escalation-error')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Discard changes' }));
    await waitFor(() => {
      expect(screen.queryByTestId('grant-config.rights.edit')).toBeNull();
    });
  });

  it('UIF-U-137 rights changed by someone else meanwhile are not overwritten', async () => {
    const h = await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      grants: { u2: [grant('b', 'operate.devices.view')] },
    });
    const user = userEvent.setup();
    await screen.findByTestId('grant-operate.devices.view');
    h.grants['u2'] = [grant('c', 'alarms.acknowledge')];
    h.versions['u2'] = 7;
    await user.click(screen.getByRole('button', { name: 'Add a permission' }));
    const dialog = await screen.findByTestId('grant-dialog');
    await user.click(within(within(dialog).getByRole('tree')).getByRole('radio', { name: /Edit rights/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Apply' }));
    expect(await screen.findByTestId('rights-conflict')).toBeTruthy();
    expect(await screen.findByTestId('grant-alarms.acknowledge')).toBeTruthy();
    expect(screen.queryByTestId('grant-config.rights.edit')).toBeNull();
    expect(h.grants['u2'].map((g) => g.permission)).toEqual(['alarms.acknowledge']);
  });

  it('UIF-U-101 own rights read-only', async () => {
    await renderUsers({
      initialEntries: ['/config/users/user-1?tab=rights'],
      grants: { 'user-1': [grant('b', 'operate.devices.view')] },
    });
    const editor = await screen.findByTestId('rights-editor');
    await within(editor).findByTestId('grant-operate.devices.view');
    expect(within(editor).getByTestId('rights-read-only').textContent).toBe(
      'You cannot change your own rights: another administrator must do it.',
    );
    expect(within(editor).queryByRole('button')).toBeNull();
  });

  it('UIF-U-102 effective rights inspector decision and explanation', async () => {
    const h = await renderUsers({
      initialEntries: ['/config/users/u2?tab=rights'],
      routes: {
        'GET /api/v1/users/{id}/effective': ({ url }) =>
          url.searchParams.get('device') === 'd2'
            ? {
                allowed: false,
                constraints: null,
                denialCode: 'rights.denied',
                explanation: [
                  {
                    grant: grant('a', 'alarms.acknowledge', { scope: { everything: false, locations: ['bldg'] } }),
                    matched: false,
                    reason: 'scope',
                  },
                ],
              }
            : {
                allowed: true,
                constraints: { requireReason: true },
                denialCode: null,
                explanation: [
                  {
                    grant: grant('a', 'alarms.acknowledge', { scope: { everything: false, locations: ['bldg'] } }),
                    matched: true,
                    reason: 'matched',
                  },
                ],
              },
      },
    });
    const inspector = await screen.findByTestId('inspector');
    const user = userEvent.setup();
    await waitFor(() => {
      expect(within(inspector).getAllByRole('option').length).toBeGreaterThan(1);
    });
    await user.selectOptions(within(inspector).getByRole('combobox', { name: 'Permission' }), 'alarms.acknowledge');
    await waitFor(() => {
      expect(within(inspector).getAllByRole('option', { name: 'Camera 1' }).length).toBe(1);
    });
    await user.selectOptions(within(inspector).getByRole('combobox', { name: 'Device' }), 'd1');
    const decision = await within(inspector).findByTestId('decision');
    await waitFor(() => {
      expect(within(inspector).getByTestId('decision').textContent).toBe('Allowed');
    });
    expect(decision.getAttribute('data-allowed')).toBe('true');
    expect(within(inspector).getByText('Reason required')).toBeTruthy();
    expect(plain(within(inspector).getByTestId('explanation').textContent)).toContain('matches');
    expect(h.server.requests.some((r) => r.url.search === '?permission=alarms.acknowledge&device=d1')).toBe(true);

    await user.selectOptions(within(inspector).getByRole('combobox', { name: 'Device' }), 'd2');
    await waitFor(() => {
      expect(within(inspector).getByTestId('decision').textContent).toBe('Denied');
    });
    expect(plain(within(inspector).getByTestId('explanation').textContent)).toContain('does not cover this device');
    expectNoUntranslatedText(inspector);
  });
});

describe('groups editor', () => {
  it('UIF-U-103 groups editor members and managers', async () => {
    const h = await renderUsers({ initialEntries: ['/config/groups'] });
    const table = await screen.findByTestId('groups');
    await within(table).findByText('Operators');
    expect(plain(within(table).getByText('Operators').closest('tr')?.textContent)).toContain('2 members');
    const user = userEvent.setup();
    await user.click(within(table).getByText('Operators'));
    const editor = await screen.findByTestId('group-editor');
    const members = within(editor).getByTestId('group-members');
    await within(members).findByText('Alice Martin');
    expect(within(members).getByText('Bob Durand')).toBeTruthy();
    expect(within(within(editor).getByTestId('group-managers')).getByText('Alice Martin')).toBeTruthy();

    await user.click(within(members).getByRole('button', { name: named('Remove Bob Durand') }));
    // The focus goes on to the next one, and not out of the list (UIF-U-254).
    expect(document.activeElement).toBe(within(members).getByRole('button', { name: named('Remove Alice Martin') }));
    await user.selectOptions(within(members).getByRole('combobox', { name: named('Add to Members') }), 'tpl');
    await user.click(within(members).getByRole('button', { name: 'Add' }));
    expect(document.activeElement).toBe(within(members).getByRole('combobox'));
    const managers = within(editor).getByTestId('group-managers');
    await user.selectOptions(within(managers).getByRole('combobox', { name: named('Add to Managers') }), 'u3');
    await user.click(within(managers).getByRole('button', { name: 'Add' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Group saved.');
    const patch = h.server.requests.find((r) => r.method === 'PATCH');
    expect(patch?.url.pathname).toBe('/api/v1/user-groups/g1');
    expect(patch?.body).toEqual({
      name: 'Operators',
      description: 'Control room',
      members: ['u2', 'tpl'],
      managers: ['u2', 'u3'],
    });
    expect(h.groups.find((g) => g.id === 'g1')?.version).toBe(5);
    expectNoUntranslatedText(document.body);
  });

  it('UIF-U-103 new group is created with its members', async () => {
    const h = await renderUsers({ initialEntries: ['/config/groups/new'] });
    const editor = await screen.findByTestId('group-editor');
    const user = userEvent.setup();
    await user.type(within(editor).getByRole('textbox', { name: 'Name' }), 'Night shift');
    const members = within(editor).getByTestId('group-members');
    await waitFor(() => {
      expect(within(members).getAllByRole('option').length).toBeGreaterThan(1);
    });
    await user.selectOptions(within(members).getByRole('combobox', { name: named('Add to Members') }), 'u3');
    await user.click(within(members).getByRole('button', { name: 'Add' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => {
      expect(h.groups.map((g) => g.name)).toContain('Night shift');
    });
    expect(
      h.server.requests.find((r) => r.url.pathname === '/api/v1/user-groups' && r.method === 'POST')?.body,
    ).toEqual({
      name: 'Night shift',
      members: ['u3'],
      managers: [],
    });
  });

  it('UIF-U-103 a group is read-only without config.users.edit unless the caller manages it', async () => {
    await renderUsers({ initialEntries: ['/config/groups/g1'], permissions: ['config.users.view'] });
    const editor = await screen.findByTestId('group-editor');
    await within(within(editor).getByTestId('group-members')).findByText('Alice Martin');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(within(editor).queryByRole('button')).toBeNull();
  });
});
