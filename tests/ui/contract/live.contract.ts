import { expect, test } from '@playwright/test';
import {
  createLiveClient,
  decodeAggregate,
  decodeDeviceDelta,
  decodeDeviceState,
  type DeviceDelta,
  type LiveClient,
  type LiveStatus,
} from '@watchpoint/live';
import type { DeviceState } from '@watchpoint/model';
import { startNode, Wpsim, type RunningNode } from '../../e2e/harness/index.ts';
import { Relay, signIn, until, type SignedClient } from './support.ts';

// Integration matrix §2.12, X-UIC-API-C-004..005: the TypeScript live client and decoders against a real node fed by
// the remote simulator (wpsim), through a TCP relay the test can cut like a network drop.

test.describe.configure({ mode: 'serial' });

const relayPort = 5085;
const doorPosition = 'doorPosition.position';

let node: RunningNode;
let wpsim: Wpsim;
let admin: SignedClient;
let relay: Relay;
const clients: LiveClient[] = [];

test.beforeAll(async () => {
  wpsim = await Wpsim.start('ui-contract');
  node = await startNode({ seed: 'm1-remote-sim.json' });
  admin = await signIn(node.url);
  relay = await Relay.start(new URL(node.url), relayPort);
});

test.afterAll(async () => {
  try {
    await Promise.all(clients.map((client) => client.stop()));
    await relay.stop();
    expect(await node.unexpectedErrors(), 'node logged unexpected errors').toEqual([]);
  } finally {
    await node.dispose();
    await wpsim.stop();
  }
});

interface Device {
  id: string;
  nativeId: string | null;
  locationId: string | null;
}

async function devices(): Promise<Device[]> {
  return until(async () => {
    const page = (await admin.api.request('GET', '/api/v1/devices?limit=500')) as { items: Device[] };
    return page.items.some((d) => d.nativeId === 'door-0001') ? page.items : undefined;
  }, 'the remote simulator doors to be imported');
}

async function live(baseUrl: string, onStatus?: (status: LiveStatus) => void): Promise<LiveClient> {
  const client = createLiveClient({
    url: `${baseUrl}/hub/v1?v=1`,
    auth: admin.auth,
    ...(onStatus ? { onStatus } : {}),
  });
  clients.push(client);
  await client.start();
  return client;
}

const enumOf = (delta: DeviceDelta) => {
  const value = delta.changed[doorPosition]?.value;
  return value?.k === 'enum' ? value.v : undefined;
};

test('X-UIC-API-C-004 live client receives simulator deltas and resumes after a socket drop', async () => {
  const door = (await devices()).find((d) => d.nativeId === 'door-0001');
  if (door === undefined) {
    throw new Error('door-0001 not imported');
  }
  const statuses: LiveStatus[] = [];
  const resyncs: string[] = [];
  const deltas: DeviceDelta[] = [];
  let snapshot: DeviceState | undefined;
  const client = await live(relay.url, (status) => statuses.push(status));
  client.subscribe(
    'devices',
    { ids: [door.id] },
    {
      onSnapshot: (items: DeviceState[]) => {
        snapshot = items.find((item) => item.id === door.id);
      },
      onDelta: (delta: DeviceDelta) => deltas.push(delta),
      onResync: (reason) => resyncs.push(reason),
      decodeSnapshotItem: decodeDeviceState,
      decodeDeltaItem: decodeDeviceDelta,
    },
  );
  const initial = await until(() => snapshot, 'the devices snapshot');
  expect(initial.id).toBe(door.id);

  // A live delta from the simulator.
  const current = initial.properties[doorPosition]?.value;
  const first = current?.k === 'enum' && current.v === 'open' ? 'closed' : 'open';
  const second = first === 'open' ? 'closed' : 'open';
  await wpsim.inject({ device: 'door-0001', props: { [doorPosition]: first } });
  await until(() => (deltas.some((d) => d.id === door.id && enumOf(d) === first) ? true : undefined), 'the delta');

  // Drop the sockets (no clean close), change the door while disconnected, then let the client reconnect.
  relay.cut();
  await until(() => (client.status === 'reconnecting' ? true : undefined), 'the client to see the drop', 10_000);
  await wpsim.inject({ device: 'door-0001', props: { [doorPosition]: second } });
  await new Promise((resolve) => setTimeout(resolve, 500));
  relay.release();
  await until(() => (client.status === 'connected' ? true : undefined), 'the client to reconnect', 40_000);

  // Resumed: the missed change arrives as a delta, without a resync or a new snapshot.
  await until(
    () => (deltas.some((d) => d.id === door.id && enumOf(d) === second) ? true : undefined),
    'the change made while disconnected',
  );
  expect(resyncs).toEqual([]);
  expect(statuses).toEqual(['connecting', 'connected', 'reconnecting', 'connected']);
});

/** Raw positional items of one topic, as recorded from the stream (snapshots and deltas). */
interface Recording {
  snapshot: (readonly unknown[])[];
  deltas: (readonly unknown[])[];
  errors: string[];
}

function record(client: LiveClient, topic: string, filter: unknown): Recording {
  const recording: Recording = { snapshot: [], deltas: [], errors: [] };
  client.subscribe<readonly unknown[], readonly unknown[]>(topic, filter, {
    onSnapshot: (items, _sequence, complete) => {
      recording.snapshot = complete ? items : [...recording.snapshot, ...items];
    },
    onDelta: (item) => recording.deltas.push(item),
    onResync: () => {
      recording.snapshot = [];
    },
    onError: (error) => recording.errors.push(error.code),
  });
  return recording;
}

const isUuid = (value: unknown) =>
  typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
/** `DateTimeOffset` on the wire: `[instant, offsetMinutes]`. */
const isInstant = (value: unknown) => Array.isArray(value) && value[0] instanceof Date && typeof value[1] === 'number';
const isInt = (value: unknown) => typeof value === 'number' || typeof value === 'bigint';
const isText = (value: unknown) => typeof value === 'string';
const orNull = (check: (value: unknown) => boolean) => (value: unknown) => value === null || check(value);

/** Checks every item's arity and field types against the C# `[Key(n)]` record. */
function expectShape(topic: string, items: readonly (readonly unknown[])[], fields: ((value: unknown) => boolean)[]) {
  expect(items.length, `${topic} items recorded`).toBeGreaterThan(0);
  for (const item of items) {
    expect(item.length, `${topic} item arity: ${JSON.stringify(item)}`).toBe(fields.length);
    fields.forEach((check, index) => {
      expect(check(item[index]), `${topic} field ${index} of ${JSON.stringify(item)}`).toBe(true);
    });
  }
}

test('X-UIC-API-C-005 MessagePack items of every M1 topic match the TypeScript decoders and DTOs', async () => {
  const all = await devices();
  const floor = all.find((d) => d.nativeId === 'door-0001')?.locationId;
  if (floor === undefined || floor === null) {
    throw new Error('door-0001 has no location');
  }
  const connection = ((await admin.api.request('GET', '/api/v1/connections')) as { items: { id: string }[] }).items[0];
  if (connection === undefined) {
    throw new Error('no connection');
  }
  const job = (await admin.api.request('POST', `/api/v1/connections/${connection.id}/discover`, { body: {} })) as {
    jobId: string;
  };
  const ids = all.map((d) => d.id);

  const client = await live(node.url);
  const recordings = {
    devices: record(client, 'devices', { ids }),
    aggregates: record(client, 'aggregates', { scopes: [{ kind: 'location', id: floor }] }),
    connections: record(client, 'connections', {}),
    system: record(client, 'system', {}),
    jobs: record(client, 'jobs', { ids: [job.jobId] }),
  };
  // Snapshots of every topic, plus device deltas from the simulator.
  await wpsim.inject({ device: 'door-0001', props: { [doorPosition]: 'open' } });
  await wpsim.inject({ device: 'door-0001', props: { [doorPosition]: 'closed' } });
  await until(
    () =>
      Object.values(recordings).every((r) => r.snapshot.length > 0) && recordings.devices.deltas.length > 0
        ? true
        : undefined,
    'a snapshot of every topic and a device delta',
  );
  for (const [topic, recording] of Object.entries(recordings)) {
    expect(recording.errors, `${topic} subscription errors`).toEqual([]);
  }

  // devices: DeviceStateItem (13 fields) and DeviceStateDeltaItem (7), through the client's decoders.
  const property = (value: unknown) =>
    Array.isArray(value) &&
    value.length === 6 &&
    orNull(isText)(value[0]) &&
    isText(value[1]) &&
    [2, 3, 4].every((i) => orNull(isInstant)(value[i])) &&
    isInt(value[5]);
  const properties = (value: unknown) =>
    value !== null && typeof value === 'object' && Object.values(value as object).every(property);
  const health = (value: unknown) =>
    Array.isArray(value) &&
    value.length === 5 &&
    isText(value[0]) &&
    Array.isArray(value[1]) &&
    orNull(isText)(value[2]) &&
    orNull(isInstant)(value[3]) &&
    orNull(isInstant)(value[4]);
  expectShape('devices snapshot', recordings.devices.snapshot, [
    isUuid,
    orNull(isText),
    isText,
    isText,
    isText,
    isText,
    isText,
    orNull(isText),
    (v) => typeof v === 'boolean',
    health,
    properties,
    isInt,
    isInstant,
  ]);
  expectShape('devices delta', recordings.devices.deltas, [
    isUuid,
    isInt,
    properties,
    orNull(health),
    orNull(isText),
    orNull((v) => typeof v === 'boolean'),
    isInstant,
  ]);
  const states = (
    (await admin.api.request('POST', '/api/v1/states/batch', { body: { ids } })) as {
      items: { id: string; overall: string; properties: Record<string, unknown> }[];
    }
  ).items;
  for (const raw of recordings.devices.snapshot) {
    const decoded = decodeDeviceState(raw);
    const rest = states.find((s) => s.id === decoded.id);
    expect(rest, `REST state of ${decoded.id}`).toBeDefined();
    expect(Object.keys(decoded.properties).sort()).toEqual(Object.keys(rest?.properties ?? {}).sort());
    expect(decoded.updatedAt).toMatch(/^\d{4}-\d{2}-\d{2}T/);
    for (const [path, state] of Object.entries(decoded.properties)) {
      expect(state.quality, `${decoded.id} ${path} quality`).not.toBe('');
    }
  }
  for (const raw of recordings.devices.deltas) {
    expect(isUuid(decodeDeviceDelta(raw).id)).toBe(true);
  }

  // aggregates: AggregateItem (4 fields); the floor's total is its devices.
  expectShape('aggregates', recordings.aggregates.snapshot, [
    isText,
    isUuid,
    isInt,
    (v) => v instanceof Map || typeof v === 'object',
  ]);
  const aggregate = decodeAggregate(recordings.aggregates.snapshot[0] ?? []);
  expect(aggregate.scopeId).toBe(floor);
  expect(Object.values(aggregate.byState).reduce((a, b) => a + b, 0)).toBe(aggregate.total);
  expect(aggregate.total).toBeGreaterThan(0);

  // connections: ConnectionStatusItem (6), system: SystemStateDto (7), jobs: JobStatusDto (7). The TypeScript side has
  // no typed decoders for these yet (UIC reads them positionally); the shapes are checked against the C# records.
  expectShape('connections', recordings.connections.snapshot, [
    isUuid,
    isText,
    orNull(isText),
    isInstant,
    isInt,
    orNull(isInstant),
  ]);
  expect(recordings.connections.snapshot.map((item) => item[0])).toContain(connection.id);
  expectShape('system', recordings.system.snapshot, [
    isUuid,
    isText,
    isText,
    (v) => typeof v === 'boolean',
    orNull(isText),
    orNull(isText),
    orNull(isInstant),
  ]);
  expectShape('jobs', recordings.jobs.snapshot, [
    isUuid,
    isText,
    isText,
    isInt,
    orNull(isText),
    orNull(isText),
    orNull(isInstant),
  ]);
  expect(recordings.jobs.snapshot[0]?.[0]).toBe(job.jobId);
});
