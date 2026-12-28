/**
 * ALM-I-035 — A rule puts an alarm on the screen of a group (ALM §14, UIO §9.2).
 * Seed m2-site. Two people of the group and one who is not in it, each at a desktop of their own.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const people = [
  { login: 'guard1', name: 'Guard One' },
  { login: 'guard2', name: 'Guard Two' },
  { login: 'desk', name: 'Front Desk' },
];
const password = 'E2e-Popup-Quay-7!';

let node: RunningNode;
let desktops: Desktop[] = [];

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  desktops = await Promise.all(people.map(() => launchDesktop()));
});

test.afterEach(async () => {
  await reportFailure(desktops[0], node);
  await Promise.all(desktops.map((desktop) => desktop.close()));
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('ALM-I-035 an alarm comes up for the group of the rule, opens from its card and goes when somebody acknowledges it', async () => {
  test.setTimeout(4 * 60_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0002');
  const play = (steps: unknown[]) =>
    admin.setSimulatorSettings('Simulator', { scenario: JSON.stringify({ loop: false, steps }) });
  // A quiet site: the timeline of the seed forces a door.
  await play([{ at: 'PT24H', device: 'door-0001', set: { 'doorPosition.position': 'closed' } }]);

  const ids: string[] = [];
  for (const { login, name } of people) {
    await admin.post('/api/v1/users', { login, displayName: name, password });
    await admin.grant(login, ['operate.devices.view', 'alarms.view', 'alarms.acknowledge']);
    ids.push((await admin.user(login)).id);
  }
  const group = await admin.post<{ id: string }>('/api/v1/user-groups', {
    name: 'Guards',
    members: ids.slice(0, 2),
    managers: [],
  });
  const rules =
    await admin.get<({ id: string; key: string; display: Record<string, unknown> } & Record<string, unknown>)[]>(
      '/api/v1/alarm-rules',
    );
  const { id, version: _version, ...content } = rules.find((rule) => rule.key === 'std.ac.door.heldOpen')!;
  await admin.publish('Guards see it', [
    {
      ref: { type: 'alarms.rule', id },
      operation: 'update',
      content: {
        ...content,
        // Below the band that opens the details by itself (UIO §9).
        priority: 400,
        display: { ...content.display, popup: false },
        actions: [{ on: 'raised', kind: 'popup', parameters: { userGroups: [group.id] } }],
      },
    },
  ]);

  await Promise.all(
    desktops.map(async (desktop, index) => {
      await desktop.addSite(node.url);
      await desktop.signIn(people[index]!.login, password);
      await expect(desktop.page.getByTestId('alarm-console')).toBeVisible({ timeout: 30_000 });
    }),
  );
  const [first, second, other] = desktops.map((desktop) => desktop.page) as [
    Desktop['page'],
    Desktop['page'],
    Desktop['page'],
  ];
  const card = (page: Desktop['page']) => page.getByTestId('alarm-popup');

  // Step 1: the door is held open → a card for both guards, none for the front desk, which has the alarm in its list.
  await play([{ at: 'PT1S', device: 'door-0002', set: { 'doorPosition.position': 'heldOpen' } }]);
  const row = (page: Desktop['page']) => page.getByTestId('alarm-row').filter({ hasText: 'Door 0002' });
  await expect(row(other)).toHaveCount(1, { timeout: 30_000 });
  for (const page of [first, second]) {
    await expect(card(page)).toHaveCount(1, { timeout: 15_000 });
    await expect(card(page)).toContainText('Door 0002');
    await expect(card(page)).toContainText('Medium');
  }
  await expect(card(other)).toHaveCount(0);

  // Step 2: loaded again, the page does not show again what was open.
  await second.reload();
  await expect(row(second)).toHaveCount(1, { timeout: 30_000 });
  await expect(card(second)).toHaveCount(0);

  // Step 3: the first guard opens the alarm from the card.
  const [alarm] = (await admin.alarms(door.id)).filter((a) => a.ruleKey === 'std.ac.door.heldOpen');
  await card(first).getByRole('button', { name: 'Open the alarm' }).click();
  await expect(first.getByTestId('alarm-details')).toHaveAttribute('data-alarm', alarm!.id);
  await expect(card(first)).toHaveCount(0);

  // The record says for how many sessions: the two guards.
  await expect
    .poll(async () => (await admin.alarm(alarm!.id)).timeline.find((e) => e.kind === 'alarm.actionExecuted')?.body, {
      timeout: 15_000,
    })
    .toMatchObject({ detail: { kind: 'popup', sessions: 2 } });
  await expect(first.getByTestId('alarm-details')).toContainText('Pop-up for 2 signed-in sessions', {
    timeout: 15_000,
  });

  // Step 4: a second door → both see it; the first acknowledges it → it goes from the screen of the second.
  await play([{ at: 'PT1S', device: 'door-0004', set: { 'doorPosition.position': 'heldOpen' } }]);
  for (const page of [first, second]) {
    await expect(card(page).filter({ hasText: 'Door 0004' })).toHaveCount(1, { timeout: 30_000 });
  }
  await card(first).filter({ hasText: 'Door 0004' }).getByRole('button', { name: 'Open the alarm' }).click();
  await first.getByTestId('details-acknowledge').click();
  await expect(card(second)).toHaveCount(0, { timeout: 15_000 });
  await expect(card(other)).toHaveCount(0);

  // Step 5: the second guard, still in the group, may no longer see alarms → the next one comes up for the first only.
  await admin.grant(people[1]!.login, ['operate.devices.view']);
  await play([{ at: 'PT1S', device: 'door-0006', set: { 'doorPosition.position': 'heldOpen' } }]);
  await expect(card(first).filter({ hasText: 'Door 0006' })).toHaveCount(1, { timeout: 30_000 });
  const third = async () => (await admin.alarms()).find((a) => a.raisedAt > alarm!.raisedAt && a.state === 'active')!;
  const executed = async () =>
    (await admin.alarm((await third()).id)).timeline.find((e) => e.kind === 'alarm.actionExecuted')?.body;
  await expect.poll(executed, { timeout: 15_000 }).toMatchObject({ detail: { kind: 'popup', sessions: 1 } });
  await expect(card(second)).toHaveCount(0);
});
