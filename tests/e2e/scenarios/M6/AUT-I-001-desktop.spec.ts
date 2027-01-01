/**
 * AUT-I-001 — automations made from templates: a fire contact opens the doors of a building that is locked down and a
 * message goes out, a camera comes up on the screen; a lockdown confirmed afterwards closes them again (spec AUT §9.1).
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  clearMail,
  launchDesktop,
  mailTo,
  newDraft,
  openSection,
  publishDraft,
  reportFailure,
  startNode,
  testMailChannel,
  videoSettings,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const guard = { login: 'guard1', name: 'Gina Guard', email: 'guard1@site.test' };
const password = 'E2e-Mailbox-Quay-7!';
const doorNames = ['door-0001', 'door-0002', 'door-0003'];

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  await clearMail();
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
});

test.afterEach(async () => {
  if (desktop !== undefined) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Somebody who gets messages, at a confirmed address. */
async function addGuard(admin: ApiDriver): Promise<void> {
  const { login, name, email } = guard;
  await admin.post('/api/v1/notification-channels', { document: testMailChannel });
  await admin.post('/api/v1/users', { login, displayName: name, password, email, language: 'en' });
  const user = await ApiDriver.signIn(login, password);
  await user.post('/api/v1/me/contact-verification', { channel: 'email' });
  const code = /\b\d{6}\b/.exec((await mailTo(email, '')).text)?.[0];
  await user.post('/api/v1/me/contact-verification/confirm', { channel: 'email', code });
}

test('AUT-I-001 a fire opens the doors and tells the guard, a lockdown afterwards closes them', async () => {
  test.setTimeout(300_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const zone = await admin.device('zone-001-01');
  const doors = await Promise.all(doorNames.map((name) => admin.device(name)));
  const building = (await admin.locationNamed('Building A')).id;
  await addGuard(admin);
  const robot = crypto.randomUUID();
  await admin.publish('A user for the automations', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.grant('night-robot', ['operate.devices.view']);

  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await newDraft(page, 'From templates');

  const form = page.getByTestId('template-form');
  const check = page.getByTestId('template-check');
  const begin = async (name: string) => {
    await openSection(page, 'Automations');
    await page.getByRole('link', { name: 'From a template' }).click();
    await page.getByRole('button', { name: new RegExp(`^Use this template: .*${name}`) }).click();
    await form.getByLabel('Script user *').selectOption(robot);
    await form.getByLabel(/^Building or area/).selectOption(building);
  };
  const choose = async (list: string, name: string) => {
    await form.getByTestId(list).getByRole('searchbox').fill(name);
    await form
      .getByTestId(list)
      .getByRole('button', { name: new RegExp(name) })
      .click();
  };

  // The fire template says what it is not, and names the rights its user lacks before anything is made.
  await begin('Fire');
  await expect(form).toContainText('does not replace the wired release');
  await form.getByRole('textbox', { name: /^Fire contacts/ }).fill('Zone 001-01');
  await form
    .getByRole('button', { name: /Zone 001-01/ })
    .first()
    .click();
  await choose('ask-people', guard.name);
  // Who sees the cameras is asked for once there is one.
  await expect(form.getByTestId('ask-watchers')).toHaveCount(0);
  await form.getByRole('textbox', { name: 'Cameras to show on screens' }).fill('Camera 0001');
  await form
    .getByRole('button', { name: /Camera 0001/ })
    .first()
    .click();
  await choose('ask-watchers', 'admin');
  await expect(form.getByRole('button', { name: 'Check' })).toBeDisabled();
  await form.getByRole('radio', { name: 'Yes' }).check();
  await form.getByRole('button', { name: 'Check' }).click();
  await expect(check).toContainText('not be switched on and published');
  await expect(check).toContainText('Night robot');
  await admin.grant('night-robot', [
    'operate.devices.view',
    'alarms.view',
    'commands.doorMode.setMode',
    'commands.priority.critical',
    'video.live',
    'automations.showOnScreens',
  ]);
  await form.getByRole('button', { name: 'Change the answers' }).click();
  await form.getByRole('button', { name: 'Check' }).click();
  await expect(check).toContainText('Nothing stands against it');
  await form.getByRole('button', { name: 'Make the automation' }).click();

  // It is switched off, and a test of it sends nothing.
  const enabled = page.getByRole('checkbox', { name: 'Switched on' });
  await expect(enabled).not.toBeChecked();
  const panel = page.getByTestId('automation-test');
  await panel.getByRole('textbox', { name: 'Device that starts it' }).fill('Zone 001-01');
  await panel
    .getByRole('button', { name: /Zone 001-01/ })
    .first()
    .click();
  await panel.getByRole('button', { name: 'Test', exact: true }).click();
  await expect(page.getByTestId('test-result')).toContainText(/Would send .*Door 0001/);
  await switchOn(page);

  await begin('Lock down');
  await choose('ask-confirmers', 'admin');
  await choose('ask-people', guard.name);
  await form.getByRole('button', { name: 'Check' }).click();
  await expect(check).toContainText('Nothing stands against it');
  await form.getByRole('button', { name: 'Make the automation' }).click();
  await switchOn(page);
  // Publishing what acts on its own asks for the password again.
  await Promise.all([publishDraft(page, 'Fire and lockdown'), confirmIdentity(page)]);

  // The doors are locked down when the contact reports the fire: they open.
  await clearMail();
  await admin.setSimulatorSettings('Simulator', {
    scenario: JSON.stringify({
      loop: false,
      steps: [
        ...doorNames.map((device) => ({ at: 'PT1S', device, set: { 'doorMode.mode': 'lockedDown' } })),
        { at: 'PT25S', device: 'zone-001-01', set: { 'zoneInput.state': 'active' } },
      ],
    }),
  });
  const modes = () => Promise.all(doors.map((door) => admin.property(door.id, 'doorMode.mode')));
  await expect.poll(modes, { timeout: 23_000 }).toEqual(doors.map(() => 'lockedDown'));
  await expect.poll(modes, { timeout: 45_000 }).toEqual(doors.map(() => 'emergencyOpen'));
  expect((await mailTo(guard.email, 'Fire')).text).toContain('Zone 001-01 reports a fire');

  // The camera is beside the work of whoever was chosen, wherever they are.
  const shown = page.getByTestId('automation-screen');
  await expect(shown).toContainText('Zone 001-01 reports a fire.');
  await expect(shown.locator('[data-player="playing"]')).toHaveCount(1, { timeout: 30_000 });
  await shown.getByRole('button', { name: /^Close what the automation/ }).click();
  await expect(shown).toHaveCount(0);

  // The last command counts: a lockdown that somebody confirms closes the same doors.
  await page.getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('navigation', { name: 'Navigator' }).getByRole('button', { name: 'Automations' }).click();
  const card = page.getByTestId('automation-start');
  await card.getByRole('button', { name: /^Start/ }).click();
  await card.getByRole('button', { name: 'Start', exact: true }).click();
  await confirmIdentity(page);
  await page.getByTestId('automation-task').getByRole('button', { name: 'Yes' }).click({ timeout: 20_000 });
  await expect.poll(modes, { timeout: 30_000 }).toEqual(doors.map(() => 'lockedDown'));
  expect(await admin.property(zone.id, 'zoneInput.state')).toBe('active');
});

/** Switches the automation of the editor on and keeps it in the draft. */
async function switchOn(page: Page): Promise<void> {
  await page.getByRole('checkbox', { name: 'Switched on' }).check();
  await page.getByRole('toolbar', { name: 'Editor actions' }).getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Saved in the draft')).toBeVisible();
}

async function confirmIdentity(page: Page): Promise<void> {
  const dialog = page.getByRole('dialog', { name: 'Confirm your identity' });
  await dialog.getByLabel('Password', { exact: true }).fill(adminPassword);
  await dialog.getByRole('button', { name: 'Verify' }).click();
}
