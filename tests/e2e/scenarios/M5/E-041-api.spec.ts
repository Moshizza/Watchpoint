/**
 * E-041 — SMS through a provider: on-call roster, delivery report, flood summary, quota (Architecture/tests/e2e-scenarios.md §6).
 * The provider is a server of the scenario. API level: there is no page for channels and rosters yet.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  reportFailure,
  SmsProvider,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

const people = [
  { login: 'op1', name: 'Olga One', phone: '+212600000001' },
  { login: 'op2', name: 'Omar Two', phone: '+212600000002' },
];
const password = 'E2e-Mailbox-Quay-7!';
const [first, second] = [people[0]!, people[1]!];
/** The windows of a flood begin at full minutes (the default is two minutes). */
const flood = 60_000;

let node: RunningNode;
let provider: SmsProvider;

test.beforeEach(async () => {
  provider = await SmsProvider.start();
  node = await startNode({
    seed: 'm2-site.json',
    settings: { Notifications: { Flood: { Window: '00:01:00' } } },
  });
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await provider?.stop();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const door = (n: number) => `door-${String(n).padStart(4, '0')}`;
const heldOpen = (n: number) => ({ at: 'PT1S', device: door(n), set: { 'doorPosition.position': 'heldOpen' } });
const forced = (n: number) => [
  { at: 'PT1S', device: door(n), set: { 'doorPosition.position': 'forced' } },
  { at: 'PT1S', device: door(n), event: 'doorPosition.forced' },
];
const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => from + i);

/** Waits for the next period to begin, so that nothing sent before counts in it. */
const next = (period: number) =>
  new Promise<void>((resolve) => setTimeout(resolve, period - (Date.now() % period) + 500));

/** Waits for the next period when less than this is left of it, so that what follows falls into one. */
async function roomIn(period: number, needed: number): Promise<void> {
  const left = period - (Date.now() % period);
  if (left < needed) {
    await next(period);
  }
}

test('E-041 SMS to who is on duty, a summary of a flood, and a quota', async () => {
  test.setTimeout(8 * 60_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await admin.device(door(20));
  const play = (steps: unknown[]) =>
    admin.setSimulatorSettings('Simulator', { scenario: JSON.stringify({ loop: false, steps }) });
  // A quiet site: the timeline of the seed forces a door.
  await play([{ at: 'PT24H', device: door(1), set: { 'doorPosition.position': 'closed' } }]);

  // Step 1: the provider, two operators with confirmed phones, a roster with op1 on duty and op2 behind.
  const channel = await admin.post<{ id: string }>('/api/v1/notification-channels', provider.channel());
  const ids: string[] = [];
  for (const { login, name, phone } of people) {
    await admin.post('/api/v1/users', { login, displayName: name, password, phone });
    await admin.grant(login, ['operate.devices.view', 'alarms.view']);
    ids.push((await admin.user(login)).id);
    const user = await ApiDriver.signIn(login, password);
    await user.post('/api/v1/me/contact-verification', { channel: 'sms' });
    await expect.poll(() => provider.to(phone).length).toBe(1);
    const code = /\b\d{6}\b/.exec(provider.to(phone)[0]!.text)?.[0];
    await user.post('/api/v1/me/contact-verification/confirm', { channel: 'sms', code });
  }
  const days = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
  const roster = await admin.post<{ id: string }>('/api/v1/rosters', {
    name: 'Night duty',
    entries: [{ order: 1, ranges: [{ days, start: '00:00:00', end: '00:00:00' }], recipients: [{ user: ids[0] }] }],
    fallback: [{ user: ids[1] }],
  });
  const duty = await admin.get<{ onDuty: { name: string }[]; usesFallback: boolean }>(
    `/api/v1/rosters/${roster.id}/on-duty`,
  );
  expect(duty).toMatchObject({ onDuty: [{ name: first.name }], usesFallback: false });

  // A forced door calls the roster when nobody acknowledged it after 5 s; a door held open is told to op1 at once.
  const rules = await admin.get<({ id: string; key: string } & Record<string, unknown>)[]>('/api/v1/alarm-rules');
  const change = (key: string, patch: Record<string, unknown>) => {
    const { id, version: _version, ...content } = rules.find((r) => r.key === key)!;
    return { ref: { type: 'alarms.rule', id }, operation: 'update', content: { ...content, ...patch } };
  };
  await admin.publish('Who is told', [
    change('std.ac.door.forced', {
      escalation: [{ after: 'PT5S', when: 'notAcknowledged', notifyGroups: [], louderSound: false }],
      actions: [
        { on: 'escalated', kind: 'notify', parameters: { channels: ['sms'], recipients: [{ roster: roster.id }] } },
      ],
    }),
    change('std.ac.door.heldOpen', {
      actions: [{ on: 'raised', kind: 'notify', parameters: { channels: ['sms'], recipients: [{ user: ids[0] }] } }],
    }),
  ]);

  // Step 2: who is on duty gets it, nobody else; the provider reports it as delivered.
  provider.taken.length = 0;
  await play(forced(1));
  await expect.poll(() => provider.taken.length, { timeout: 45_000 }).toBe(1);
  const call = provider.taken[0]!;
  expect(call.to).toBe(first.phone);
  expect(call.text).toContain('Door forced');
  expect(await provider.delivered({ ...call, id: crypto.randomUUID() }), 'an unknown message').not.toBe(204);
  expect(await provider.delivered(call)).toBe(204);
  const [alarm] = (await admin.alarms()).filter((a) => a.ruleKey === 'std.ac.door.forced');
  const statuses = async () =>
    (await admin.alarm(alarm!.id)).timeline
      .filter((e) => e.kind === 'alarm.notificationStatus')
      .map((e) => [e.body?.['recipientLabel'], e.body?.['status']]);
  await expect.poll(statuses, { timeout: 15_000 }).toEqual([
    [first.name, 'sent'],
    [first.name, 'delivered'],
  ]);

  // Step 3: fifteen alarms at once are five SMS and one that sums up the others.
  // The SMS of step 2 counts in its window: five more need another one.
  await next(flood);
  provider.taken.length = 0;
  await play(range(2, 16).map(heldOpen));
  await expect.poll(() => provider.taken.length, { timeout: 30_000 }).toBe(5);
  await expect.poll(() => provider.taken.length, { timeout: flood + 45_000 }).toBe(6);
  const summary = provider.taken[5]!;
  expect(summary.text).toMatch(/^10 alarms/);
  expect(provider.to(second.phone), 'op2 is told of nothing').toEqual([]);

  // Step 4: with a quota that is used up nothing more goes out, and the site is told once.
  const { version } = (
    await admin.get<{ items: { id: string; version: number }[] }>('/api/v1/notification-channels')
  ).items.find((c) => c.id === channel.id)!;
  await admin.raw('PUT', `/api/v1/notification-channels/${channel.id}`, {
    body: provider.channel({ perRecipientPerHour: 1 }),
    headers: { 'if-match': `"${version}"` },
  });
  // The quota and what is said about it count for each full hour.
  await roomIn(3_600_000, 120_000);
  await roomIn(flood, 40_000);
  await play(range(17, 20).map(heldOpen));
  const held = async () =>
    (
      await admin.get<{ items: { status: string; error: string | null }[] }>('/api/v1/notifications/messages?limit=200')
    ).items.filter((m) => m.status === 'held' && m.error === 'quota').length;
  // One of the four can still go when a new hour has just begun.
  await expect.poll(held, { timeout: 45_000 }).toBeGreaterThanOrEqual(3);
  expect(provider.taken.length).toBeLessThanOrEqual(7);
  const query = new URLSearchParams({
    from: new Date(Date.now() - 60 * 60_000).toISOString(),
    to: new Date(Date.now() + 60_000).toISOString(),
    kind: 'notifications.quotaReached',
  });
  await expect
    .poll(async () => (await admin.get<{ items: unknown[] }>(`/api/v1/events?${query}`)).items.length, {
      timeout: 20_000,
    })
    .toBe(1);
});
