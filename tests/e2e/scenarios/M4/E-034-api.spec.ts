/**
 * E-034 — Remote host pairing, WAN cut and buffering (Architecture/tests/e2e-scenarios.md §5).
 * The other site is a network of containers (harness/remote.ts): the real host program on a machine of its own, and a
 * net-snmp device that only this machine reaches. Its way to the node goes through Toxiproxy. The cut is short, with a short
 * `Hosts:ReplayAlarmCutoff`: IHO-I-011 keeps the same link cut for longer than the host's longest retry delay.
 * API level: there is no page of hosts yet.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  remoteDevice,
  RemoteSite,
  remoteSettings,
  reportFailure,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';
import { readFile } from 'node:fs/promises';

const connectionName = 'Warehouse switch';
const cutoffSeconds = 5;
const cutSide = 'net.interface.operStatus';

interface Host {
  id: string;
  kind: string;
  state: string;
  connections: string[];
}

let node: RunningNode;
let site: RemoteSite | undefined;

test.beforeEach(async () => {
  site = await RemoteSite.start();
  node = await startNode({
    seed: 'm2-site.json',
    settings: { Hosts: { ...remoteSettings.Hosts, ReplayAlarmCutoff: `PT${cutoffSeconds}S` } },
  });
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  if (test.info().status !== test.info().expectedStatus) {
    console.log(await site?.log());
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await site?.remove();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-034 remote host pairing, WAN cut and buffering', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const building = await admin.location('/HQ/Building A');
  const hosts = async () => (await admin.get<{ items: Host[] }>('/api/v1/hosts')).items;

  // Step 1: a code, and the pairing on the other machine.
  const { code, hostId } = await admin.post<{ code: string; hostId: string }>('/api/v1/hosts/pairing-codes', {
    name: 'Warehouse',
  });
  const { fingerprintSha256 } = await admin.get<{ fingerprintSha256: string }>('/api/v1/system/ca');
  await site!.pair(code, fingerprintSha256);
  const hostState = async () => (await hosts()).find((host) => host.id === hostId)?.state;
  await expect.poll(hostState, { timeout: 30_000 }).toBe('ready');

  // Step 2: a connection there. The host has no package yet: the node gives it one.
  const { id: connection } = await admin.post<{ id: string }>('/api/v1/connections', {
    name: connectionName,
    packageId: 'watchpoint.integration.snmp',
    serverType: 'snmp.agent',
    locationId: building.id,
    settings: {
      agents: [{ id: 'switch', address: remoteDevice.address, profiles: ['if-mib-ports'], interval: 'PT10S' }],
      traps: { port: remoteDevice.trapPort },
    },
    secrets: { 'community:default': 'public' },
    autoImport: true,
    hostMode: 'remote',
    hostId,
  });
  const state = () => admin.connectionState(connectionName);
  await expect.poll(state, { timeout: 60_000 }).toBe('connected');
  // The port that is not the way to the host, so that it can really go down.
  const index = Number(
    await site!.device(
      `way=$(ip route get $(getent hosts remote-host | cut -d' ' -f1) | sed -n 's/.* dev \\([^ ]*\\).*/\\1/p'); ` +
        `for port in /sys/class/net/eth*; do [ "\${port##*/}" = "$way" ] || cat $port/ifindex; done`,
    ),
  );
  const port = await admin.device(`if${index}`, 30_000, building.id);
  expect(port.type.id).toBe('net.switch-port');
  const operStatus = async () =>
    ((await admin.state(port.id)).properties[cutSide]?.value as { v: string } | undefined)?.v;
  await expect.poll(operStatus, { timeout: 30_000 }).toBe('up');

  const started = new Date();
  const heard = async (kind: string) =>
    (await admin.events(port.id, started, new Date(Date.now() + 1000))).filter((event) => event.kind === kind);
  await site!.trap(index, 'linkUp');
  await expect.poll(async () => (await heard('net.interface.linkUp')).length, { timeout: 15_000 }).toBe(1);

  await admin.post('/api/v1/alarm-rules', {
    id: crypto.randomUUID(),
    key: 'e2e.linkDown',
    name: { default: 'Port down' },
    enabled: true,
    scope: { types: ['net.switch-port'] },
    trigger: { type: 'event', kinds: ['net.interface.linkDown'], end: { type: 'immediate' } },
    priority: 400,
    lifecycle: { repeat: 'newAlarm' },
  });
  const portAlarms = async () =>
    (await admin.alarms(port.id)).filter((alarm) => alarm.ruleKey === 'e2e.linkDown').length;
  await site!.trap(index, 'linkDown');
  await expect.poll(portAlarms, { timeout: 15_000 }).toBe(1);

  // Step 3: the link is cut. The port flaps ten times and stays down; nobody here learns it.
  await site!.cut();
  await expect.poll(hostState, { timeout: 15_000 }).toBe('unavailable');
  await expect.poll(async () => (await admin.state(port.id)).serverUnavailable, { timeout: 15_000 }).toBe(true);
  const from = Date.now();
  await site!.device(`ip link set $(basename $(dirname $(grep -lx ${index} /sys/class/net/*/ifindex))) down`);
  for (let flap = 0; flap < 10; flap += 1) {
    await site!.trap(index, 'linkUp');
    await site!.trap(index, 'linkDown');
  }
  const until = Date.now();
  await expect.poll(() => Date.now() - until, { timeout: 30_000 }).toBeGreaterThan(cutoffSeconds * 1000);
  const during = async () => [...(await heard('net.interface.linkUp')), ...(await heard('net.interface.linkDown'))];
  expect(await during(), 'nothing crossed the cut link').toHaveLength(2);

  // Step 4: it is back. Every trap once, with the time it was heard at, in order; no alarm for what is long over.
  await site!.restore();
  await expect.poll(hostState, { timeout: 70_000 }).toBe('ready');
  await expect.poll(async () => (await during()).length, { timeout: 15_000 }).toBeGreaterThanOrEqual(22);
  await expect.poll(operStatus, { timeout: 30_000 }).toBe('down');
  await expect.poll(async () => (await admin.state(port.id)).serverUnavailable).toBe(false);
  const times = (await during())
    .map((event) => ({ kind: event.kind, at: Date.parse(event.sourceTime ?? event.receivedTime) }))
    .sort((a, b) => a.at - b.at)
    .slice(2);
  expect(times.map((event) => event.kind)).toEqual(
    Array.from({ length: 10 }, () => ['net.interface.linkUp', 'net.interface.linkDown']).flat(),
  );
  expect(times.at(0)!.at).toBeGreaterThanOrEqual(from);
  expect(times.at(-1)!.at).toBeLessThanOrEqual(until + 1000);
  // The devices only went with their host: nobody is told, and nothing but the trap made an alarm.
  const all = await admin.events(port.id, started, new Date(Date.now() + 1000));
  expect(all.map((event) => event.kind).filter((kind) => kind.startsWith('health.'))).toEqual([]);
  console.log('TMP', new Date(from).toISOString(), new Date(until).toISOString(), JSON.stringify(await admin.alarms(port.id)), JSON.stringify(all));
  expect((await admin.alarms(port.id)).map((alarm) => alarm.ruleKey)).toEqual(['e2e.linkDown']);
  // The next one is heard live and raises its alarm: the second, so none of the ten made one.
  await site!.trap(index, 'linkDown');
  await expect.poll(portAlarms, { timeout: 15_000 }).toBe(2);

  // Step 5: a host in use stays; one that is not in use goes, and cannot come back.
  await expect(admin.raw('DELETE', `/api/v1/hosts/${hostId}`)).rejects.toThrow('iho.host.in_use');
  await admin.patch(`/api/v1/connections/${connection}`, { hostMode: 'isolated', hostId: null });
  await admin.raw('DELETE', `/api/v1/hosts/${hostId}`);
  const refused = async () =>
    (await readFile(node.logFile, 'utf8')).split('\n').filter((line) => line.includes(hostId) && /revoked/.test(line));
  await expect.poll(async () => (await refused()).length, { timeout: 30_000 }).toBeGreaterThan(0);
  expect((await hosts()).map((host) => host.id)).not.toContain(hostId);
});
