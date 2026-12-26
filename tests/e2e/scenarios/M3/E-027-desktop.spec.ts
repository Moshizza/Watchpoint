/**
 * E-027 — MFA and step-up for a critical command (Architecture/tests/e2e-scenarios.md §4).
 * One person at a desktop, with an authenticator application of their own: set-up, the next sign-in, and a command that
 * asks once more who is there.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  Authenticator,
  launchDesktop,
  m3Password,
  openDevice,
  openLocation,
  operatorPermissions,
  prepareM3,
  reportFailure,
  sendCommandFromPage,
  showDevice,
  startNode,
  type Command,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm3-site.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-027 MFA and step-up for a critical command', async () => {
  // A code is taken once, and there is one every 30 s.
  test.slow();
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  const everywhere = { everything: true };
  await admin.setGrants('op4', [
    ...operatorPermissions
      .filter((permission) => permission !== 'commands.*')
      .map((permission) => ({ permission, scope: everywhere })),
    { permission: 'commands.armable.disarm', scope: everywhere, constraints: { requireStepUp: true } },
  ]);
  const op4 = await admin.user('op4');
  await admin.patch(`/api/v1/users/${op4.id}`, { mfa: 'required' });

  // Step 1: the set-up at the first sign-in; the recovery codes are shown until they are kept.
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.enterPassword('op4', m3Password);
  const setup = page.getByTestId('second-factor-setup');
  await expect(setup.getByTestId('second-factor-qr')).toBeVisible({ timeout: 15_000 });
  const authenticator = new Authenticator((await setup.locator('code').textContent()) ?? '');
  await setup.getByLabel(/Enter the six digits/).fill(await authenticator.nextCode());
  await setup.getByRole('button', { name: 'Confirm' }).click();
  const recovery = page.getByTestId('recovery-codes');
  await expect(recovery.getByRole('listitem')).toHaveCount(10);
  await expect(recovery.getByRole('button', { name: 'Continue' })).toBeDisabled();
  await recovery.getByRole('checkbox').check();
  await recovery.getByRole('button', { name: 'Continue' }).click();
  await expect(recovery).toHaveCount(0);
  expect(await admin.get(`/api/v1/users/${op4.id}`)).toMatchObject({ mfaEnrolled: true });

  // Step 2: from now on the code after the password, and only a right one.
  // The work place is there first: who signs out while it still subscribes leaves a refused call in the log.
  await openLocation(page, ['HQ', 'Building A']);
  await showDevice(page, 'Area 001');
  await page.getByRole('button', { name: 'User menu' }).click();
  await page.getByRole('menuitem', { name: 'Sign out' }).click();
  await desktop.enterPassword('op4', m3Password);
  const factor = page.getByTestId('second-factor');
  const code = factor.getByLabel('Code from your authenticator app');
  await code.fill(authenticator.wrongCode());
  await code.press('Enter');
  await expect(factor.getByRole('alert')).toContainText('The code was not accepted');
  await code.fill(await authenticator.nextCode());
  await code.press('Enter');
  await expect(page.getByRole('heading', { name: 'Sign in' })).toHaveCount(0);

  // Step 3: the command asks who is there; the code of the application answers.
  const buildingA = await admin.locationNamed('Building A');
  const area = await admin.device('area-001', 30_000, buildingA.id);
  await openLocation(page, ['HQ', 'Building A']);
  await openDevice(page, 'Area 001');
  await page.getByRole('tab', { name: 'Commands' }).click();
  const disarm = page.getByTestId('command-armable.disarm');
  await expect(disarm.getByTestId('command-button')).toBeEnabled({ timeout: 15_000 });
  await sendCommandFromPage(page, disarm, { confirm: true });
  const stepUp = page.getByTestId('step-up');
  await stepUp.getByTestId('step-up-factor').click();
  await stepUp.getByTestId('step-up-secret').fill(await authenticator.nextCode());
  await page.getByRole('button', { name: 'Verify' }).click();
  await expect(disarm.getByTestId('command-status').last()).toHaveAttribute('data-state', /succeeded|verified/, {
    timeout: 15_000,
  });
  const commands = async () =>
    (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${area.id}`)).items.map(({ command }) => command);
  expect(await commands()).toEqual(['armable.disarm']);
  await expect
    .poll(async () => {
      const items = await admin.audit<{ outcome: string; actor: { id: string } }>('identity.stepUp');
      return items.map(({ outcome, actor }) => ({ outcome: outcome.toLowerCase(), who: actor.id }));
    })
    .toEqual([{ outcome: 'success', who: op4.id }]);

  // Step 4: the proof was for that command (CMD §5): the next one asks again, and without an answer nothing is sent.
  await sendCommandFromPage(page, disarm, { confirm: true });
  await expect(stepUp).toBeVisible();
  await page.getByRole('button', { name: 'Cancel' }).click();
  await expect(stepUp).toHaveCount(0);
  expect(await commands()).toEqual(['armable.disarm']);
});
