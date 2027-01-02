/**
 * E-040 — Alarm e-mail notification with timeline status (Architecture/tests/e2e-scenarios.md §6). A rule changed in the
 * editor sends a critical alarm to a group, each member in the own language; messages wait for a mail server that is away.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  clearMail,
  launchDesktop,
  mailServer,
  mailTo,
  nodeUrl,
  reportFailure,
  sql,
  startNode,
  testMailChannel,
  type Alarm,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const people = [
  { login: 'op1', name: 'Olga One', language: 'en', email: 'op1@site.test' },
  { login: 'op2', name: 'Omar Two', language: 'ar', email: 'op2@site.test' },
];
const password = 'E2e-Mailbox-Quay-7!';
const ruleKey = 'std.ac.door.forced';

/** Two doors are forced soon after the simulator starts, a third one when the mail server is away. */
const forced = (door: string, at: number) => [
  { at: `PT${at}S`, device: door, set: { 'doorPosition.position': 'forced' } },
  { at: `PT${at}S`, device: door, event: 'doorPosition.forced' },
];

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  await mailServer('start');
  await clearMail();
  node = await startNode({ seed: 'm2-site.json', settings: { Notifications: { PublicWebUrl: nodeUrl } } });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  // The scenario lets a message fail for good.
  const errors = (await node?.unexpectedErrors([/dead-lettered/])) ?? [];
  await node?.dispose();
  await mailServer('start');
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Two operators who confirmed their addresses, in one group. */
async function operators(admin: ApiDriver): Promise<void> {
  const members: string[] = [];
  for (const { login, name, language, email } of people) {
    await admin.post('/api/v1/users', { login, displayName: name, password, email, language });
    await admin.grant(login, ['operate.devices.view', 'alarms.view']);
    members.push((await admin.user(login)).id);
    const user = await ApiDriver.signIn(login, password);
    await user.post('/api/v1/me/contact-verification', { channel: 'email' });
    const code = /\b\d{6}\b/.exec((await mailTo(email, '')).text)?.[0];
    await user.post('/api/v1/me/contact-verification/confirm', { channel: 'email', code });
  }
  await admin.post('/api/v1/user-groups', { name: 'Operators', members });
}

/** The open alarm of a door, once it is there. */
async function alarmOf(admin: ApiDriver, door: string, timeout: number): Promise<Alarm> {
  const { id } = await admin.device(door);
  let found: Alarm | undefined;
  await expect
    .poll(async () => (found = (await admin.alarms(id)).find((a) => a.ruleKey === ruleKey)), { timeout })
    .toBeDefined();
  return found!;
}

interface Message {
  id: string;
  status: string;
  attempts: number;
}

const messages = async (admin: ApiDriver, alarm: string) =>
  (await admin.get<{ items: Message[] }>(`/api/v1/notifications/messages?alarmId=${alarm}`)).items;

test('E-040 an alarm goes to the mailboxes of a group', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  // The timeline of the seed forces the same door, before the rule is changed.
  await admin.quietSimulator('Simulator');
  await admin.device('door-0001');

  // Step 1: the mail server and a test message (no page yet); the rule gets its message in the editor.
  await admin.post('/api/v1/notification-channels', { document: testMailChannel });
  await admin.post('/api/v1/notifications/test', { channelInstance: 'email-default', address: 'test@site.test' });
  await mailTo('test@site.test', '');
  await operators(admin);

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  await page.getByTestId('side-switch').getByRole('radio', { name: 'Configuration' }).click();
  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill('Tell the operators');
  await page.getByTestId('draft-picker').getByRole('button', { name: 'Create' }).click();
  await page.getByRole('link', { name: 'Alarm rules' }).click();
  await page.getByTestId('rules-table').getByRole('link', { name: 'Door forced' }).first().click();
  const editor = page.getByTestId('object-editor');
  await editor.getByRole('spinbutton', { name: 'Priority' }).fill('50');
  const actions = editor.getByTestId('actions');
  await actions.getByRole('button', { name: 'Add action' }).click();
  const added = actions.getByTestId(/^action-\d+$/).last();
  await added.getByLabel('Kind').selectOption({ label: 'Notification' });
  await added.getByRole('checkbox', { name: 'E-mail' }).check();
  await added.getByRole('searchbox').fill('oper');
  await added.getByRole('button', { name: /^Operators/ }).click();
  await editor.getByRole('button', { name: 'Save' }).click();
  await expect(editor.getByText('Saved in the draft')).toBeVisible();
  await page.getByTestId('draft-bar').getByRole('button', { name: 'Publish…' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publish', exact: true }).click();
  const rule = async () =>
    (await admin.get<{ key: string; priority: number }[]>('/api/v1/alarm-rules')).find((r) => r.key === ruleKey);
  await expect.poll(async () => (await rule())?.priority, { timeout: 30_000 }).toBe(50);
  await page.getByRole('dialog').getByText('Close', { exact: true }).click();

  // Step 2: the door is forced; each operator gets it in the own language, with a link to the alarm.
  await clearMail();
  await admin.setSimulatorSettings('Simulator', {
    scenario: JSON.stringify({ loop: false, steps: forced('door-0001', 3) }),
  });
  const alarm = await alarmOf(admin, 'door-0001', 30_000);
  expect(alarm.band).toBe('critical');
  const english = await mailTo('op1@site.test', '[Critical]', 10_000);
  const arabic = await mailTo('op2@site.test', '[حرجة]', 10_000);
  for (const mail of [english, arabic]) {
    expect(mail.html).toContain(`${nodeUrl}/alarms/${alarm.id}`);
  }
  expect(arabic.html).toMatch(/dir="?rtl/);
  expect(english.html).not.toMatch(/dir="?rtl/);

  // Step 3: the timeline of the alarm names both.
  await page.getByTestId('side-switch').getByRole('radio', { name: 'Operation' }).click();
  await page.getByTestId('alarm-row').filter({ hasText: 'Door 0001' }).first().dblclick();
  const sent = page.getByTestId('alarm-timeline').getByTestId('timeline-entry').filter({ hasText: 'Message sent' });
  await expect(sent).toHaveCount(2, { timeout: 30_000 });
  for (const { name } of people) {
    await expect(sent.filter({ hasText: name })).toHaveCount(1);
  }

  // Step 4: the mail server is away; the messages are tried again, then given up, and go out once it is back.
  await mailServer('stop');
  await admin.setSimulatorSettings('Simulator', {
    scenario: JSON.stringify({ loop: false, steps: forced('door-0002', 3) }),
  });
  const second = await alarmOf(admin, 'door-0002', 30_000);
  await expect
    .poll(async () => (await messages(admin, second.id)).map((m) => [m.status, m.attempts > 0]), { timeout: 30_000 })
    .toEqual([
      ['queued', true],
      ['queued', true],
    ]);
  // The later attempts are up to 30 minutes apart: the last one is brought forward for one message.
  const [first, other] = await messages(admin, second.id);
  await sql(
    node.database,
    `update wp_notifications.messages set attempts = 5, next_attempt_at = now() where id = '${first!.id}'`,
  );
  const statusOf = async (id: string) => (await messages(admin, second.id)).find((m) => m.id === id)?.status;
  await expect.poll(() => statusOf(first!.id), { timeout: 60_000 }).toBe('deadLetter');
  await mailServer('start');
  await admin.post(`/api/v1/notifications/messages/${first!.id}/retry`);
  await expect.poll(() => statusOf(first!.id), { timeout: 30_000 }).toBe('sent');
  await expect.poll(() => statusOf(other!.id), { timeout: 90_000 }).toBe('sent');
  await mailTo('op1@site.test', '[Critical]');
  await mailTo('op2@site.test', '[حرجة]');
});
