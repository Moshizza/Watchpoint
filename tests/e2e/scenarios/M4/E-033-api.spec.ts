/**
 * E-033 — Isolated host crash and recovery (Architecture/tests/e2e-scenarios.md §5).
 * The remote simulator runs in the node first and is moved to an isolated host by a publish. The host process is killed
 * for real (SIGKILL by the pid of its timeline): `wpsim` keeps the events injected meanwhile, so what the site made and
 * what the event log holds can be compared one by one. API level: there is no page of hosts yet.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  readEventLog,
  reportFailure,
  startNode,
  Wpsim,
  wpsimUrl,
  type RunningNode,
} from '../../harness/index.ts';

const connectionName = 'Simulator in a host';

interface Host {
  id: string;
  kind: string;
  state: string;
  connections: string[];
}
interface HostEvent {
  at: string;
  kind: string;
  detail: string;
}
interface ConnectionEvent {
  at: string;
  state: string;
  reason: { key?: string; code?: string } | null;
}

let node: RunningNode;
let wpsim: Wpsim | undefined;

test.beforeEach(async () => {
  wpsim = await Wpsim.start('E-033');
  node = await startNode({ seed: 'm2-site.json' });
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  // Step 3 is a crash loop on purpose, and the node says so once.
  const errors = (await node?.unexpectedErrors([/Host \S+ crash loop; faulted for/])) ?? [];
  await node?.dispose();
  await wpsim?.stop();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** How often WP_LOG holds each `accessEvents.granted` of a device, by the `holderName` marker. */
async function countsOf(deviceId: string, markers: readonly string[]): Promise<Record<string, number>> {
  const counts = Object.fromEntries(markers.map((marker) => [marker, 0]));
  for (const record of await readEventLog()) {
    const { dev, body } = record.envelope as {
      dev?: string;
      body?: { path?: string; payload?: { holderName?: { v?: unknown } } };
    };
    const marker = body?.payload?.holderName?.v;
    if (record.kind === 'event' && dev === deviceId && typeof marker === 'string' && marker in counts) {
      counts[marker] = counts[marker]! + 1;
    }
  }
  return counts;
}

test('E-033 isolated host crash and recovery', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const building = await admin.location('/HQ/Building A');
  const { id: connection } = await admin.post<{ id: string }>('/api/v1/connections', {
    name: connectionName,
    packageId: 'watchpoint.integration.simulator',
    serverType: 'sim.server',
    locationId: building.id,
    settings: { mode: 'remote', url: wpsimUrl, profile: 'office', seed: 42 },
    secrets: {},
    autoImport: true,
    hostMode: 'inProcess',
  });
  const state = () => admin.connectionState(connectionName);
  await expect.poll(state, { timeout: 30_000 }).toBe('connected');
  const door = await admin.device('door-0001', 30_000, building.id);

  const hostOfConnection = async () =>
    (await admin.get<{ items: Host[] }>('/api/v1/hosts')).items.find((host) => host.connections.includes(connection));
  const timeline = async (host: string) =>
    (await admin.get<{ items: HostEvent[] }>(`/api/v1/hosts/${host}/timeline`)).items;
  const starts = async (host: string) => (await timeline(host)).filter((entry) => entry.kind === 'ready');
  expect(await hostOfConnection(), 'the connection runs in the node').toBeUndefined();

  // A system event is no device event: a rule of the site makes the alarm.
  await admin.post('/api/v1/alarm-rules', {
    id: crypto.randomUUID(),
    key: 'e2e.hostCrashLoop',
    name: { default: 'Host in a crash loop' },
    enabled: true,
    scope: { system: true },
    trigger: { type: 'event', kinds: ['sysevent:integrations.hostCrashLoop'], end: { type: 'immediate' } },
    priority: 700,
    lifecycle: { repeat: 'newAlarm' },
  });

  // Step 1: the connection moves to an isolated host by a draft.
  const drafted = await admin.post<{ id: string }>('/api/v1/drafts', { name: 'read' });
  const { document } = await admin.get<{ document: { content: Record<string, unknown> } }>(
    `/api/v1/drafts/${drafted.id}/objects/integrations.connection/${connection}`,
  );
  await admin.publish('Isolated', [
    {
      ref: { type: 'integrations.connection', id: connection },
      operation: 'update',
      content: { ...document.content, hostMode: 'isolated' },
    },
  ]);
  await expect.poll(async () => (await hostOfConnection())?.state, { timeout: 30_000 }).toBe('ready');
  await expect.poll(state, { timeout: 30_000 }).toBe('connected');
  const host = (await hostOfConnection())!;
  expect(host.kind).toBe('isolated');

  /** Kills the process of the newest start, and resolves with how many starts there were. */
  const killHost = async () => {
    const ready = await starts(host.id);
    const pid = Number(/pid (\d+)/.exec(ready.at(-1)?.detail ?? '')?.[1]);
    expect(pid, 'the timeline names the process').toBeGreaterThan(1);
    process.kill(pid, 'SIGKILL');
    return ready.length;
  };

  // Step 2: events before, while and after the host is dead.
  const run = Date.now().toString(36);
  const markers: string[] = [];
  const grant = async (count: number) => {
    for (let n = 0; n < count; n += 1) {
      const marker = `e2e-${run}-${markers.length}`;
      markers.push(marker);
      await wpsim!.inject({ device: 'door-0001', event: 'accessEvents.granted', payload: { holderName: marker } });
    }
  };
  await grant(20);
  const killedAt = Date.now();
  const startsBefore = await killHost();
  await grant(20);
  await expect.poll(async () => (await starts(host.id)).length, { timeout: 5_000 }).toBe(startsBefore + 1);
  await expect.poll(state, { timeout: 5_000 }).toBe('connected');
  const states = (await admin.get<{ items: ConnectionEvent[] }>(`/api/v1/connections/${connection}/events`)).items;
  const since = states.filter((entry) => Date.parse(entry.at) >= killedAt);
  expect(JSON.stringify(since), 'the connection says why it was away').toContain('hostRestarted');
  await grant(1);
  // The last one went through the new host, behind everything the host before it had left open.
  await expect.poll(async () => (await countsOf(door.id, markers))[markers.at(-1)!], { timeout: 15_000 }).toBe(1);
  await expect
    .poll(async () => Object.values(await countsOf(door.id, markers)).every((count) => count > 0), { timeout: 15_000 })
    .toBe(true);
  expect(await countsOf(door.id, markers)).toEqual(Object.fromEntries(markers.map((marker) => [marker, 1])));

  // Step 3: it dies after every start, until the supervisor gives up (the crash of step 2 counts).
  const failures = async () => (await timeline(host.id)).filter((entry) => entry.kind === 'exited').length;
  while ((await failures()) < 5) {
    const before = await killHost();
    await expect
      .poll(async () => (await starts(host.id)).length > before || (await hostOfConnection())?.state === 'faulted', {
        timeout: 30_000,
      })
      .toBe(true);
  }
  await expect.poll(async () => (await hostOfConnection())?.state).toBe('faulted');
  expect((await timeline(host.id)).map((entry) => entry.kind)).toContain('crashLoop');
  await expect.poll(state).toBe('faulted');
  const crashAlarm = async () => (await admin.alarms()).filter((alarm) => alarm.ruleKey === 'e2e.hostCrashLoop').length;
  await expect.poll(crashAlarm, { timeout: 15_000 }).toBe(1);

  // Step 4: nothing kills it any more.
  await admin.post(`/api/v1/hosts/${host.id}/restart`);
  await expect.poll(async () => (await hostOfConnection())?.state, { timeout: 15_000 }).toBe('ready');
  await expect.poll(state, { timeout: 15_000 }).toBe('connected');
  await grant(1);
  await expect.poll(async () => (await countsOf(door.id, markers))[markers.at(-1)!], { timeout: 15_000 }).toBe(1);

  // Step 5: the node dies, in the middle of the events, and the site goes on without it.
  await grant(20);
  await node.kill();
  await grant(20);
  await node.start();
  const again = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => again.connectionState(connectionName), { timeout: 60_000 }).toBe('connected');
  await grant(1);
  await expect.poll(async () => (await countsOf(door.id, markers))[markers.at(-1)!], { timeout: 15_000 }).toBe(1);
  await expect
    .poll(async () => Object.values(await countsOf(door.id, markers)).every((count) => count > 0), { timeout: 15_000 })
    .toBe(true);
  expect(await countsOf(door.id, markers)).toEqual(Object.fromEntries(markers.map((marker) => [marker, 1])));
});
