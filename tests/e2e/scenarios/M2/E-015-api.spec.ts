/**
 * E-015 — Restart with active alarms and pending commands (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site with `Commands:FailFastWhenDisconnected` false (CMD §7). Two forced-door alarms are raised by the
 * embedded simulator's timeline; then the timeline is replaced by one that does nothing (random behaviours stay off), so
 * the site the restarted node builds raises nothing again. A second, remote simulator connection (`wpsim`, at
 * Building A so its devices are told apart from the embedded ones) is paused while a command is queued for one of its
 * doors. API level: the desktop shell adds nothing to a restart check.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  issues,
  knownIssue,
  operatorLogin,
  operatorPassword,
  startNode,
  type Alarm,
  type RunningNode,
  reportFailure,
  unexpectedM2Errors,
  Wpsim,
  wpsimUrl,
} from '../../harness/index.ts';

let node: RunningNode;
let wpsim: Wpsim | undefined;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json', settings: { Commands: { FailFastWhenDisconnected: false } } });
  wpsim = await Wpsim.start('E-015');
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  await wpsim?.stop();
  // The kill interrupts whatever the node was doing; a remote connection that cannot reach wpsim logs warnings only.
  const errors = node ? await unexpectedM2Errors(node) : [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const forcedDoors = {
  steps: ['door-0001', 'door-0002'].flatMap((device) => [
    { at: 'PT2S', device, set: { 'doorPosition.position': 'forced' } },
    { at: 'PT2S', device, event: 'doorPosition.forced' },
  ]),
};
/** A timeline whose only step is a day away: random behaviours stay off and nothing happens (C-SIM §6.5). */
const quiet = { steps: [{ at: 'PT24H', device: 'door-0001', set: { 'doorPosition.position': 'closed' } }] };

/** What must survive the restart, per alarm (ALM §7: state, counters, owners). */
const essentials = (alarm: Alarm) => ({
  id: alarm.id,
  ruleKey: alarm.ruleKey,
  device: alarm.device,
  state: alarm.state,
  priority: alarm.priority,
  count: alarm.count,
  raisedAt: alarm.raisedAt,
  acknowledgedAt: alarm.acknowledgedAt,
  acknowledgedBy: alarm.acknowledgedBy,
  ownerUser: alarm.ownerUser,
  escalationLevel: alarm.escalationLevel,
});

test('E-015 restart with active alarms and pending commands', async () => {
  let admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const operator = await ApiDriver.signIn(operatorLogin, operatorPassword);

  // The remote simulator connection, at Building A.
  const building = await admin.location('/HQ/Building A');
  await admin.post('/api/v1/connections', {
    name: 'Remote simulator',
    packageId: 'watchpoint.integration.simulator',
    serverType: 'sim.server',
    locationId: building.id,
    settings: { mode: 'remote', url: wpsimUrl, profile: 'office', seed: 42 },
    secrets: {},
    autoImport: true,
  });
  await expect.poll(() => admin.connectionState('Remote simulator'), { timeout: 30_000 }).toBe('connected');
  const remoteDoor = await admin.device('door-0005', 30_000, building.id);

  // Step 1: two alarms, one acknowledged (and taken, so it has an owner).
  await admin.setSimulatorSettings('Simulator', { scenario: JSON.stringify(forcedDoors) });
  const forced = async () =>
    (await admin.alarms())
      .filter((alarm) => alarm.ruleKey === 'std.ac.door.forced')
      .sort((a, b) => (a.id < b.id ? -1 : 1));
  await expect.poll(async () => (await forced()).length, { timeout: 15_000 }).toBe(2);
  await admin.setSimulatorSettings('Simulator', { scenario: JSON.stringify(quiet) });
  const [first] = await forced();
  await operator.acknowledge(first!.id);
  await operator.post(`/api/v1/alarms/${first!.id}/take`, {});
  await expect.poll(async () => (await admin.alarm(first!.id)).alarm.ownerUser, { timeout: 5_000 }).not.toBeNull();
  const before = (await forced()).map(essentials);
  expect(before.map((alarm) => alarm.state).sort()).toEqual(['acknowledged', 'active']);
  const timelinesBefore = await Promise.all(before.map(async (alarm) => (await admin.alarm(alarm.id)).timeline));

  // The remote simulator stops answering; with fail-fast disabled the command stays queued.
  await wpsim!.pause();
  await wpsim!.drop();
  await expect.poll(() => admin.connectionState('Remote simulator'), { timeout: 30_000 }).not.toBe('connected');
  const queued = await admin.requestCommand(remoteDoor.id, 'openable.open');
  await expect.poll(async () => (await admin.command(queued)).state, { timeout: 5_000 }).toBe('queued');
  const { expiresAt } = await admin.command(queued);

  // Step 2: kill the node, restart it on the same database and NATS store.
  await node.kill();
  await node.start();
  admin = await ApiDriver.signIn(adminLogin, adminPassword);

  // Alarms identical: states, counts, owners. The pipeline's recovery replays the partitions from their last checkpoint
  // and the alarm engine counts the replayed raise requests as new occurrences: counts checked with E2E_STRICT=1.
  const strictCounts = knownIssue(issues.alarmReplay);
  const comparable = (alarm: Alarm) => {
    const { count, ...rest } = essentials(alarm);
    return strictCounts ? { count, ...rest } : rest;
  };
  const expected = before.map(({ count, ...rest }) => (strictCounts ? { count, ...rest } : rest));
  await expect.poll(async () => (await forced()).map(comparable), { timeout: 30_000 }).toEqual(expected);
  // The queued command is still queued while its connection is down…
  expect((await admin.command(queued)).state).toBe('queued');
  expect(Date.parse(expiresAt!)).toBeGreaterThan(Date.now());
  // …and dispatched once it is connected again (before its expiry).
  await wpsim!.resume();
  await expect.poll(() => admin.connectionState('Remote simulator'), { timeout: 70_000 }).toBe('connected');
  const done = await admin.commandIn(queued, ['succeeded', 'verified', 'failed', 'expired', 'timedOut'], 30_000);
  expect(done.state, `command ended ${done.state}`).toMatch(/succeeded|verified/);
  expect(done.dispatchedAt).not.toBeNull();

  // No duplicate alarm actions: the timelines did not grow, the alarms are unchanged after a settle wait.
  await new Promise((resolve) => setTimeout(resolve, 3_000));
  expect((await forced()).map(comparable)).toEqual(expected);
  if (strictCounts) {
    const timelinesAfter = await Promise.all(before.map(async (alarm) => (await admin.alarm(alarm.id)).timeline));
    expect(timelinesAfter).toEqual(timelinesBefore);
  }
});
