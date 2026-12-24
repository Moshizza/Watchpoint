/**
 * E-012 — Refused and unverified commands (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site; the operator opens door-0003 from its device page. Failure injection uses the simulator's `failures`
 * setting (C-SIM §4, same format as the `setFailures` diagnostics action, whose REST endpoint is not served yet, #277): a
 * settings change restarts the connection on a new simulated site.
 */
import { expect, test, type Locator, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  launchDesktop,
  openDevice,
  openLocation,
  operatorLogin,
  operatorPassword,
  sendCommandFromPage,
  setLanguage,
  simulatorText,
  startNode,
  type Command,
  type Desktop,
  type RunningNode,
  reportFailure,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/**
 * Sends "Open" from the device page, waits for that new command to end in `state` (API), then returns the inline
 * status, which now follows it (a previous status lingers 10 s with the same state, UIO §10.1).
 */
async function open(page: Page, command: Locator, admin: ApiDriver, deviceId: string, state: string): Promise<Locator> {
  const list = async () =>
    (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${deviceId}`)).items.filter(
      (c) => c.command === 'openable.open',
    );
  const before = new Set((await list()).map((c) => c.id));
  await expect(command.getByTestId('command-button')).toBeEnabled({ timeout: 15_000 });
  await sendCommandFromPage(page, command, { confirm: true });
  await expect
    .poll(async () => (await list()).filter((c) => !before.has(c.id)).map((c) => c.state), { timeout: 15_000 })
    .toEqual([state]);
  const status = command.getByTestId('command-status').last();
  await expect(status).toHaveAttribute('data-state', state);
  return status;
}

test('E-012 refused and unverified commands', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const door = await admin.device('door-0003');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Door 0003');
  await page.getByRole('tab', { name: 'Commands' }).click();
  const command = page.getByTestId('command-openable.open');

  // Step 1: the simulator refuses openable.open → Failed with the translated refusal, in en, fr and ar.
  await admin.setSimulatorSettings('Simulator', {
    failures: [{ command: 'openable.open', mode: 'refuse', probability: 1 }],
  });
  for (const culture of ['en', 'fr', 'ar'] as const) {
    if (culture !== 'en') {
      await setLanguage(page, culture);
    }
    const status = await open(page, command, admin, door.id, 'failed');
    await expect(status).toContainText(await simulatorText(culture, 'errors.refused'));
  }
  await setLanguage(page, 'en');
  const refused = (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${door.id}`)).items;
  expect(refused).toHaveLength(3);
  expect(refused[0]!.failure).toMatchObject({ category: 'refusedBySystem' });

  // Step 2: door mode lockedDown, then "Open" → Failed with the simulator's "locked down" message.
  // The refusal of step 1 ends; then `lockedDown`, set by the operator.
  await admin.setSimulatorSettings('Simulator', { failures: [] });
  // `lockedDown` is critical by argument: the prompt asks for the reason and the step-up proof before sending.
  const setMode = page.getByTestId('command-doorMode.setMode');
  await sendCommandFromPage(page, setMode, {
    confirm: false,
    parameters: async (form) => {
      await form.getByRole('combobox').selectOption('lockedDown');
    },
  });
  const dialog = page.getByTestId('confirm-dialog');
  await dialog.getByTestId('command-reason').fill('Lockdown drill');
  await dialog.getByTestId('dialog-confirm').click();
  await page.getByTestId('step-up-secret').fill(operatorPassword);
  await page.getByTestId('dialog-confirm').click();
  await expect.poll(() => admin.property(door.id, 'doorMode.mode'), { timeout: 15_000 }).toBe('lockedDown');
  const lockedDown = await open(page, command, admin, door.id, 'failed');
  await expect(lockedDown).toContainText(await simulatorText('en', 'errors.lockedDown'));

  // Step 3: success without effect → Succeeded then Unverified; alarm std.command.unverified raised.
  await admin.setSimulatorSettings('Simulator', {
    failures: [{ command: 'openable.open', mode: 'noEffect', probability: 1 }],
  });
  await expect(command.getByTestId('command-button')).toBeEnabled({ timeout: 15_000 });
  await sendCommandFromPage(page, command, { confirm: true });
  const status = command.getByTestId('command-status').last();
  await expect(status).toHaveAttribute('data-state', 'succeeded', { timeout: 15_000 });
  // The inline status collapses into the journal 10 s after "Succeeded" (UIO §10.1); verification gives up later, at
  // the command's verification deadline (CMD §7).
  const [succeeded] = (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${door.id}`)).items.filter(
    (c) => c.command === 'openable.open' && c.completedAt !== null && c.failure === null,
  );
  expect(succeeded, 'succeeded command').toBeDefined();
  const unverified = await admin.commandIn(succeeded!.id, ['unverified', 'verified'], 60_000);
  expect(unverified.state).toBe('unverified');
  await expect
    .poll(async () => (await admin.alarms(door.id)).map((alarm) => alarm.ruleKey), { timeout: 15_000 })
    .toContain('std.command.unverified');
  const alarm = (await admin.alarms(door.id)).find((a) => a.ruleKey === 'std.command.unverified')!;
  // The console list is virtualised (rows out of view are not rendered): check the door's own Alarms tab.
  await page.getByRole('tab', { name: 'Alarms' }).click();
  await expect(page.getByTestId('device-alarms').locator(`[data-alarm="${alarm.id}"]`)).toHaveCount(1, {
    timeout: 15_000,
  });
});
