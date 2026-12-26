import { focusManager } from '@tanstack/react-query';
import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { page, problem, type Handler } from '@watchpoint/operation/testing';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it } from 'vitest';
import { renderUsers } from './test-support/users.tsx';
import { newLdap, newOidc, newProvider, type ProviderRecord, type ProviderTestResult } from './users/providersApi.ts';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const path = '/api/v1/identity-providers';

const corp: ProviderRecord = {
  ...newProvider('ldap'),
  id: 'p1',
  name: 'Corp AD',
  hasSecret: true,
  version: 4,
  mappings: [{ group: 'CN=Guards,DC=corp', templateUserId: 'tpl', userGroupIds: ['g1'] }],
  ldap: {
    ...newLdap(),
    servers: ['ldaps://dc1.corp:636'],
    bindDn: 'CN=svc,DC=corp',
    userSearchBase: 'DC=corp',
  },
};
const sso: ProviderRecord = {
  ...newProvider('oidc'),
  id: 'p2',
  name: 'Corp SSO',
  enabled: false,
  hasSecret: true,
  version: 2,
  oidc: { ...newOidc(), issuer: 'https://login.corp', clientId: 'watchpoint', confidentialClient: true },
};

async function render(entry: string, routes: Record<string, Handler> = {}, administrator = true) {
  const providers = [corp, sso];
  return renderUsers({
    initialEntries: [entry],
    permissions: ['config.users.view', 'config.users.edit'],
    administrator,
    routes: {
      [`GET ${path}`]: () => page(providers),
      [`GET ${path}/{id}`]: ({ params }) =>
        providers.find((provider) => provider.id === params['id']) ?? problem(404, 'identity.provider.not_found'),
      ...routes,
    },
  });
}

afterEach(() => {
  focusManager.setFocused(undefined);
});

describe('directories', () => {
  it('UIF-U-186 lists the providers; without the right of an administrator nothing can be changed', async () => {
    await render('/config/directories', {}, false);
    const table = await screen.findByTestId('directories');
    const rows = within(table)
      .getAllByRole('row')
      .slice(1)
      .map((row) => Array.from(row.children, (cell) => cell.textContent));
    expect(rows).toEqual([
      ['Corp AD', 'Directory (LDAP)', 'ldaps://dc1.corp:636', 'Yes'],
      ['Corp SSO', 'Single sign-on (OpenID Connect)', 'https://login.corp', 'No'],
    ]);
    expect(screen.queryByRole('link', { name: 'New directory (LDAP)' })).toBeNull();
    expectNoUntranslatedText(document.body);

    await userEvent.setup().click(within(table).getByRole('link', { name: 'Corp AD' }));
    const editor = await screen.findByTestId('directory-editor');
    expect((within(editor).getByLabelText('Service account') as HTMLInputElement).readOnly).toBe(true);
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Test the connection' })).toBeNull();
  });

  it('UIF-U-187 creates a directory; what the server refuses is shown at its field', async () => {
    const user = userEvent.setup();
    const sent: Record<string, unknown>[] = [];
    await render('/config/directories/new-ldap', {
      [`POST ${path}`]: ({ body }) => {
        sent.push(body as Record<string, unknown>);
        return sent.length === 1
          ? problem(400, 'common.validation.failed', {
              errors: [
                { path: '/ldap/bindDn', code: 'common.value.invalid_format', args: {} },
                { path: '/mappings/0', code: 'identity.provider.mapping_empty', args: {} },
              ],
            })
          : corp;
      },
    });
    const editor = await screen.findByTestId('directory-editor');
    const field = (name: string) => within(editor).getByLabelText(name);
    // The attribute with the name of a person has the same label, further down.
    await user.type(within(editor).getAllByLabelText('Name')[0] as HTMLElement, ' Corp AD ');
    await user.type(field('Servers'), 'ldaps://dc1.corp:636{Enter}  ldaps://dc2.corp:636{Enter}');
    await user.type(field('Service account'), 'svc');
    await user.type(field('Password of the service account'), 'bind-Password-1');
    await user.type(field('Where to look for people'), 'DC=corp');
    await user.click(within(editor).getByRole('button', { name: 'OpenLDAP' }));
    await user.type(field('Where to look for groups'), 'OU=groups');
    await user.click(within(editor).getByRole('button', { name: 'Add a group' }));
    await user.type(field('Group in the directory (DN)'), 'CN=Guards');
    expectNoUntranslatedText(document.body);
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(field('Service account').getAttribute('aria-invalid')).toBe('true'));
    expect(document.activeElement, 'the first refused field').toBe(field('Service account'));
    expect(within(within(editor).getByTestId('provider-mapping')).getByRole('alert').textContent).toBe(
      'A mapping needs a template or at least one user group.',
    );
    expect(sent[0]).toMatchObject({
      name: 'Corp AD',
      kind: 'ldap',
      secret: 'bind-Password-1',
      provisioning: 'jit',
      ldap: {
        servers: ['ldaps://dc1.corp:636', 'ldaps://dc2.corp:636'],
        tls: 'ldaps',
        userFilter: '(&(objectClass=inetOrgPerson)(uid={login}))',
        groupMembership: 'groupSearch',
        groupSearchBase: 'OU=groups',
        groupFilter: '(member={dn})',
        attributes: { uniqueId: 'entryUUID' },
      },
    });

    await user.selectOptions(field('Template'), 'Operator template');
    await user.click(within(editor).getByRole('checkbox', { name: 'Guards' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Saved.')).toBeTruthy();
    expect(sent[1]).toMatchObject({ mappings: [{ group: 'CN=Guards', templateUserId: 'tpl', userGroupIds: ['g2'] }] });
    expect(screen.getByRole('heading', { name: 'Corp AD' })).toBeTruthy();
  });

  it('UIF-U-188 a stored secret is never shown, kept when nothing is typed, and goes with a client that becomes public', async () => {
    const user = userEvent.setup();
    const puts: { body: Record<string, unknown>; ifMatch: string | null }[] = [];
    await render('/config/directories/p2', {
      [`PUT ${path}/{id}`]: ({ body, request }) => {
        puts.push({ body: body as Record<string, unknown>, ifMatch: request.headers.get('If-Match') });
        return { ...sso, version: sso.version + puts.length };
      },
    });
    const editor = await screen.findByTestId('directory-editor');
    const secret = within(editor).getByLabelText('Client secret') as HTMLInputElement;
    expect([secret.type, secret.value]).toEqual(['password', '']);
    expect(within(editor).getByText(/A secret is stored/)).toBeTruthy();
    await user.type(within(editor).getByLabelText('Claim with the groups'), 'roles');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Saved.');
    expect(puts[0]?.ifMatch).toBe('"2"');
    expect(puts[0]?.body).not.toHaveProperty('secret');
    expect(puts[0]?.body).toMatchObject({ oidc: { claims: { groups: 'roles', displayName: 'name' } } });

    await user.click(screen.getByRole('checkbox', { name: 'The client has a secret' }));
    expect(screen.queryByLabelText('Client secret')).toBeNull();
    expect(screen.queryByText('Saved.'), 'the form is another one now').toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]).toMatchObject({ ifMatch: '"3"', body: { secret: '', oidc: { confidentialClient: false } } });
  });

  it('UIF-U-191 keeps what was typed when somebody else saved meanwhile, and asks', async () => {
    const user = userEvent.setup();
    let current = corp;
    const puts: { body: Record<string, unknown>; ifMatch: string | null }[] = [];
    await render('/config/directories/p1', {
      [`GET ${path}/{id}`]: () => current,
      [`PUT ${path}/{id}`]: ({ body, request }) => {
        const ifMatch = request.headers.get('If-Match');
        if (ifMatch !== `"${String(current.version)}"`) {
          return problem(412, 'common.version.conflict');
        }
        puts.push({ body: body as Record<string, unknown>, ifMatch });
        current = { ...current, ...(body as Partial<ProviderRecord>), version: current.version + 1 };
        return current;
      },
    });
    const field = (name: string) => screen.getAllByLabelText(name)[0] as HTMLInputElement;
    const backToTheWindow = () => {
      act(() => {
        focusManager.setFocused(false);
        focusManager.setFocused(true);
      });
    };
    const others = (change: Partial<ProviderRecord>) => {
      current = { ...current, ...change, version: current.version + 1 };
    };
    await screen.findByTestId('directory-editor');
    const save = () => screen.getByRole('button', { name: 'Save' }) as HTMLButtonElement;

    // Refused by the server: the form stays as it is.
    others({ name: 'Head office', ldap: { ...newLdap(), ...corp.ldap, bindDn: 'CN=new,DC=corp' } });
    await user.clear(field('Where to look for people'));
    await user.type(field('Where to look for people'), 'OU=staff');
    await user.click(save());
    const prompt = await screen.findByTestId('conflict-prompt');
    expect(prompt.textContent).toContain('Someone changed this object meanwhile.');
    expect(field('Where to look for people').value).toBe('OU=staff');
    expect(save().disabled).toBe(true);

    // Their changes with mine on top.
    await user.click(within(prompt).getByRole('button', { name: 'Reload and keep my changes' }));
    expect(screen.queryByTestId('conflict-prompt')).toBeNull();
    expect(field('Name').value).toBe('Head office');
    await user.click(save());
    await screen.findByText('Saved.');
    expect(puts).toMatchObject([
      { ifMatch: '"5"', body: { name: 'Head office', ldap: { bindDn: 'CN=new,DC=corp', userSearchBase: 'OU=staff' } } },
    ]);

    // Read again while something is typed, as when the window gets the focus; then theirs, without mine.
    await user.type(field('Name'), ' 2');
    others({ name: 'Main office' });
    backToTheWindow();
    await user.click(within(await screen.findByTestId('conflict-prompt')).getByRole('button', { name: 'Reload' }));
    expect(field('Name').value).toBe('Main office');

    // With nothing typed the newer one is simply shown.
    others({ name: 'Third name' });
    backToTheWindow();
    await waitFor(() => expect(field('Name').value).toBe('Third name'));
    expect(screen.queryByTestId('conflict-prompt')).toBeNull();
  });

  it('UIF-U-189 tests the settings of the form and shows each step in plain words', async () => {
    const user = userEvent.setup();
    const asked: unknown[] = [];
    const passed = { outcome: 'passed', reason: null } as const;
    const result: ProviderTestResult = {
      passed: false,
      servers: [
        {
          address: 'ldaps://dc1.corp:636',
          steps: ['connect', 'account', 'users', 'person'].map((step) => ({ step, ...passed })),
        },
        {
          address: 'ldaps://dc2.corp:636',
          steps: [
            { step: 'connect', outcome: 'failed', reason: 'certificate' },
            { step: 'account', outcome: 'notChecked', reason: null },
          ],
        },
      ],
      person: {
        displayName: 'Jane Doe',
        email: 'jane@corp.example',
        phone: null,
        groups: ['CN=Guards,DC=corp'],
        groupCount: 1,
        mappings: [0],
      },
    };
    await render('/config/directories/p1', {
      [`POST ${path}/test`]: ({ body }) => {
        asked.push(body);
        return result;
      },
    });
    const editor = await screen.findByTestId('directory-editor');
    await user.type(within(editor).getByLabelText('Servers'), '{Enter}ldaps://dc2.corp:636');
    await user.type(within(editor).getByLabelText('Look for a person (login, optional)'), 'jdoe');
    await user.click(within(editor).getByRole('button', { name: 'Test the connection' }));

    const answer = await screen.findByTestId('provider-test');
    expect(asked).toEqual([
      expect.objectContaining({
        id: 'p1',
        login: 'jdoe',
        provider: expect.objectContaining({
          ldap: expect.objectContaining({ servers: ['ldaps://dc1.corp:636', 'ldaps://dc2.corp:636'] }) as unknown,
        }) as unknown,
      }),
    ]);
    expect(within(answer).getByRole('status').textContent).toBe('The test failed.');
    const second = within(answer).getAllByTestId('provider-test-server')[1] as HTMLElement;
    expect(second.querySelector('[data-step="connect"]')?.textContent).toBe(
      'FailedConnection and certificateThe certificate of the server is not trusted.',
    );
    expect(second.querySelector('[data-step="account"]')?.textContent).toBe('Not checkedService account');
    const person = plain(within(answer).getByTestId('provider-test-person').textContent);
    expect(person).toContain('Jane Doe');
    expect(person).toContain('Groups above that matchCN=Guards,DC=corp');
    expectNoUntranslatedText(answer);

    // The answer is about settings that are not in the form any more.
    await user.type(within(editor).getByLabelText('Service account'), 'x');
    expect(screen.queryByTestId('provider-test')).toBeNull();
  });

  it('UIF-U-190 deletes a provider after a question', async () => {
    const user = userEvent.setup();
    const h = await render('/config/directories/p1', {
      [`DELETE ${path}/{id}`]: () => new Response(null, { status: 204 }),
    });
    await screen.findByTestId('directory-editor');
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    const dialog = await screen.findByTestId('confirm-dialog');
    expect(plain(dialog.textContent)).toContain('People who sign in with “Corp AD” can no longer do so.');
    expect(h.server.requests.some((r) => r.method === 'DELETE')).toBe(false);
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }));
    expect(await screen.findByTestId('directories')).toBeTruthy();
    expect(h.server.requests.filter((r) => r.method === 'DELETE').map((r) => r.url.pathname)).toEqual([`${path}/p1`]);
  });

  it('UIF-U-192 asks before unsaved text is left behind, and not after a save or a deletion', async () => {
    const user = userEvent.setup();
    await render('/config/directories/new-ldap', {
      [`POST ${path}`]: () => corp,
      [`DELETE ${path}/{id}`]: () => new Response(null, { status: 204 }),
    });
    const away = () => user.click(within(screen.getByTestId('config-navigator')).getByRole('link', { name: 'Users' }));
    const question = () => screen.queryByRole('dialog', { name: 'Leave without saving?' });
    const name = () => within(screen.getByTestId('directory-editor')).getAllByLabelText('Name')[0] as HTMLInputElement;
    await screen.findByTestId('directory-editor');
    await user.type(name(), 'Corp AD');
    await away();
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    expect(name().value).toBe('Corp AD');

    // Saved: the page of the stored directory opens without a question.
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Saved.')).toBeTruthy();
    expect(question()).toBeNull();

    // Deleted with unsaved text: what was typed goes with it.
    await user.type(name(), '!');
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    await user.click(within(await screen.findByTestId('confirm-dialog')).getByRole('button', { name: 'Delete' }));
    expect(await screen.findByTestId('directories')).toBeTruthy();
    expect(question()).toBeNull();
  });
});
