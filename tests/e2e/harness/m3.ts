import { expect, type Page } from '@playwright/test';
import { adminLogin, adminPassword } from './index.ts';
import { operatorPassword, operatorPermissions } from './m2.ts';
import type { ApiDriver } from './api.ts';
import { launchDesktop, type Desktop } from './desktop.ts';
import type { RunningNode } from './node.ts';

/** The people of `m3-site.json` (e2e-scenarios §4). All but the administrator have the same development password. */
export const m3Password = operatorPassword;

/** What `config1` and `config2` may do: configure and publish, but not take over somebody else's lock. */
const configuratorPermissions: readonly string[] = [
  // Nobody gives a right they do not have (RGT §5.3): the rights copy needs the operator's.
  ...operatorPermissions,
  'config.registry.view',
  'config.registry.edit',
  'config.alarms.view',
  'config.alarms.edit',
  'config.integrations.view',
  'config.integrations.edit',
  'config.integrations.operate',
  'config.users.view',
  'config.users.edit',
  'config.rights.view',
  'config.rights.edit',
  'config.publish',
  'config.maintenance',
];

/** The operation rights of the template `tpl-operator-a`: Building A, doors opened only with a reason. */
const templatePermissions: readonly string[] = ['operate.devices.view', 'operate.events.view', 'alarms.view'];

/**
 * Completes the seed through the API: the dev seed creates users without rights and no group (HST §9). The template
 * user `tpl-operator-a` (Building A), the group `Night shift` with `op1`…`op3`, and the grants.
 */
export async function prepareM3(admin: ApiDriver): Promise<{ group: string; template: string }> {
  for (const name of ['A', 'B', 'C']) {
    await expect.poll(() => admin.connectionState(`Simulator ${name}`), { timeout: 30_000 }).toBe('connected');
  }
  const [buildingA, { id: template }] = await Promise.all([
    admin.locationNamed('Building A'),
    admin.post<{ id: string }>('/api/v1/users', {
      login: 'tpl-operator-a',
      displayName: 'Operator of Building A',
      kind: 'template',
    }),
  ]);
  const inA = { everything: false, locations: [buildingA.id] };
  await admin.setGrants('tpl-operator-a', [
    ...templatePermissions.map((permission) => ({ permission, scope: inA })),
    { permission: 'commands.openable.*', scope: inA, constraints: { requireReason: true } },
  ]);
  await admin.grant('config1', configuratorPermissions);
  await admin.grant('config2', configuratorPermissions);
  await admin.grant('op4', operatorPermissions);
  const members = await Promise.all(['op1', 'op2', 'op3'].map(async (login) => (await admin.user(login)).id));
  const group: { id: string } = await admin.post('/api/v1/user-groups', { name: 'Night shift', members, managers: [] });
  return { group: group.id, template };
}

/** A person at a desktop of their own, on the configuration side (UIF §4). */
export async function openConfiguration(node: RunningNode, login: string): Promise<Desktop> {
  const desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(login, login === adminLogin ? adminPassword : m3Password);
  await desktop.page.getByRole('radio', { name: 'Configuration' }).click();
  return desktop;
}

/** Opens a section of the configuration navigator. */
export async function openSection(page: Page, name: string): Promise<void> {
  await page.getByTestId('config-navigator').getByRole('link', { name, exact: true }).click();
}

/** Creates a draft from the picker above the navigator and makes it the active one (UIF §5.1). */
export async function newDraft(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill(name);
  await page.getByRole('button', { name: 'Create' }).click();
  await expect(page.getByTestId('draft-bar')).toContainText(name);
}

/**
 * Publishes the active draft from its bar and returns the version. With `takeOver`, others published the same objects
 * first: the user is told so and takes their changes over, `takeOver` decides what conflicts (UIF §5.4, §5.6).
 */
export async function publishDraft(page: Page, comment: string, takeOver?: () => Promise<void>): Promise<number> {
  await page.getByTestId('draft-bar').getByRole('button', { name: 'Publish…' }).click();
  const dialog = page.getByTestId('publish-dialog');
  await dialog.getByLabel('Comment').fill(comment);
  await dialog.getByRole('button', { name: 'Publish', exact: true }).click();
  if (takeOver !== undefined) {
    await expect(dialog.getByTestId('publish-result')).toContainText('Other changes were published since you started');
    await dialog.getByRole('button', { name: 'Take over the other changes' }).click();
    await takeOver();
    await expect(dialog.getByLabel('Comment')).toHaveValue(comment);
    await dialog.getByRole('button', { name: 'Publish', exact: true }).click();
  }
  const result = dialog.getByTestId('publish-result');
  await expect(result).toContainText(/Published as version \d+/);
  const version = Number(/version (\d+)/.exec((await result.textContent()) ?? '')?.[1]);
  await dialog.getByRole('button', { name: 'Close' }).last().click();
  await expect(dialog).toHaveCount(0);
  return version;
}
