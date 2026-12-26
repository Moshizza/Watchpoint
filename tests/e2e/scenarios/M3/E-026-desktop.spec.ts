/**
 * E-026 — LDAP sign-in with group mapping (Architecture/tests/e2e-scenarios.md §4).
 * A person of the company directory gets the rights and the user group of the mapping, and loses them with it.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  directory,
  directoryServer,
  launchDesktop,
  leaveDirectoryGroup,
  openLocation,
  prepareM3,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  await directoryServer('start');
  node = await startNode({ seed: 'm3-site.json' });
});

test.afterEach(async () => {
  for (const desktop of desktops) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  await directoryServer('stop');
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

interface MappedGrant {
  permission: string;
  sourceJson: string;
}

test('E-026 LDAP sign-in with group mapping', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const { group, template } = await prepareM3(admin);
  const templateGrants = await grantsOf(admin, template);

  // Step 1: the provider, with the group of the company mapped to the template and the user group. The test before it is
  // saved finds the person and the mapping they will have.
  const settings = {
    name: 'Company directory',
    kind: 'ldap',
    provisioning: 'jit',
    secret: directory.bindSecret,
    ldap: directory.settings,
    mappings: [{ group: directory.guards, templateUserId: template, userGroupIds: [group] }],
  };
  expect(
    await admin.post('/api/v1/identity-providers/test', { provider: settings, login: directory.login }),
  ).toMatchObject({ passed: true, person: { displayName: 'Guard Seven', groups: [directory.guards], mappings: [0] } });
  const provider: { id: string } = await admin.post('/api/v1/identity-providers', settings);

  // Step 2: the first sign-in creates the person, with what the mapping gives.
  const { page } = await signInAtDesktop();
  await openLocation(page, ['HQ', 'Building A']);
  await expect(treeItem(page, /Building [BC]/)).toHaveCount(0);

  const guard = await admin.user(directory.login);
  expect(await admin.get(`/api/v1/users/${guard.id}`)).toMatchObject({
    displayName: 'Guard Seven',
    authSource: 'directory',
  });
  expect(await membersOf(admin, group)).toContain(guard.id);
  const mapped = await grantsOf(admin, guard.id);
  expect(permissionsOf(mapped)).toEqual(permissionsOf(templateGrants));
  for (const { sourceJson } of mapped) {
    expect(JSON.parse(sourceJson)).toMatchObject({
      kind: 'directoryMapping',
      providerId: provider.id,
      groupDn: directory.guards,
      templateUser: template,
    });
  }

  // Step 3: out of the group in the company, out of the rights at the next sign-in.
  await leaveDirectoryGroup(directory.login, directory.guards);
  await desktops.pop()!.close();
  const { page: again } = await signInAtDesktop();
  await expect(again.getByRole('heading', { name: 'Sign in' })).toHaveCount(0);
  await expect.poll(() => grantsOf(admin, guard.id)).toEqual([]);
  expect(await membersOf(admin, group)).not.toContain(guard.id);
  await expect(treeItem(again, /./)).toHaveCount(0);

  // Step 4: without the directory its people are refused, and told why; the local administrator is not.
  await directoryServer('stop');
  await expect(ApiDriver.signIn(directory.login, directory.password)).rejects.toMatchObject({
    code: 'identity.directory.unavailable',
  });
  await ApiDriver.signIn(adminLogin, adminPassword);
});

async function signInAtDesktop(): Promise<Desktop> {
  const desktop = await launchDesktop();
  desktops.push(desktop);
  await desktop.addSite(node.url);
  await desktop.signIn(directory.login, directory.password);
  return desktop;
}

const treeItem = (page: Page, name: RegExp) => page.getByRole('tree').first().getByRole('treeitem', { name });

async function grantsOf(admin: ApiDriver, user: string): Promise<MappedGrant[]> {
  return (await admin.get<{ grants: MappedGrant[] }>(`/api/v1/users/${user}/grants`)).grants;
}

const permissionsOf = (grants: MappedGrant[]) => grants.map((grant) => grant.permission).sort();

async function membersOf(admin: ApiDriver, group: string): Promise<string[]> {
  return (await admin.get<{ members: string[] }>(`/api/v1/user-groups/${group}`)).members;
}
