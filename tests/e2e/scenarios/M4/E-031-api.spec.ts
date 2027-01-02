/**
 * E-031 — Modbus I/O and analog thresholds (Architecture/tests/e2e-scenarios.md §5).
 * The gateway is a real Modbus TCP server of the harness with two units: eight inputs and eight outputs on one, four
 * analog inputs on the other. What the node wrote is read from the units, not from the node. API level.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  ModbusGateway,
  operatorLogin,
  operatorPassword,
  reportFailure,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

const connectionName = 'Plant room';
let node: RunningNode;
let gateway: ModbusGateway | undefined;

test.beforeEach(async () => {
  gateway = await ModbusGateway.start();
  node = await startNode({ seed: 'm2-site.json' });
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await gateway?.stop();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-031 Modbus I/O and analog thresholds', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await grantOperator(admin);
  const operator = await ApiDriver.signIn(operatorLogin, operatorPassword);
  const building = await admin.location('/HQ/Building A');
  const io = gateway!.unit(1);
  const analog = gateway!.unit(2);
  [20, 21, 22, 23].forEach((value, n) => analog.setFloat(n * 2, value));

  // Step 1: both templates of the package.
  const before = new Set((await admin.devices()).map((device) => device.id));
  await admin.post('/api/v1/connections', {
    name: connectionName,
    packageId: 'watchpoint.integration.modbus',
    serverType: 'modbus.server',
    locationId: building.id,
    settings: {
      host: '127.0.0.1',
      port: gateway!.port,
      units: [
        { unitId: 1, template: 'generic-io-8di-8do' },
        { unitId: 2, template: 'generic-analog-4ai' },
      ],
    },
    secrets: {},
    autoImport: true,
  });
  await expect.poll(() => admin.connectionState(connectionName), { timeout: 30_000 }).toBe('connected');
  const imported = async () => (await admin.devices()).filter((device) => !before.has(device.id));
  const named = (kind: string, count: number) => Array.from({ length: count }, (_, n) => `${kind}-${n + 1}`);
  await expect
    .poll(async () => (await imported()).map((device) => device.nativeId).sort(), { timeout: 30_000 })
    .toEqual([...named('ai', 4), ...named('di', 8), ...named('do', 8)]);
  const device = async (nativeId: string) => (await imported()).find((found) => found.nativeId === nativeId)!.id;
  const ai = await Promise.all(named('ai', 4).map(device));
  const value = (id: string) => admin.property(id, 'measurement.value');
  await expect.poll(() => Promise.all(ai.map(value))).toEqual([20, 21, 22, 23]);

  // Step 2: an input changes, and an analog value goes over the limit that the administrator gave the device.
  const di3 = await device('di-3');
  await expect.poll(() => admin.property(di3, 'binaryValue.value')).toBe(false);
  io.discreteInputs.set(2, true);
  await expect.poll(() => admin.property(di3, 'binaryValue.value'), { timeout: 2_000 }).toBe(true);
  const drafted = await admin.post<{ id: string }>('/api/v1/drafts', { name: 'read' });
  const { document } = await admin.get<{ document: { content: Record<string, unknown> } }>(
    `/api/v1/drafts/${drafted.id}/objects/registry.device/${ai[0]}`,
  );
  const attributes = { ...(document.content['attributes'] as object | undefined), alarmAbove: { k: 'dec', v: '50' } };
  await admin.publish('Limit', [
    { ref: { type: 'registry.device', id: ai[0]! }, operation: 'update', content: { ...document.content, attributes } },
  ]);
  const thresholds = async () =>
    (await admin.alarms()).filter((alarm) => alarm.ruleKey === 'std.analog.threshold').map((alarm) => alarm.device);
  expect(await thresholds(), 'under the limit').toEqual([]);
  analog.setFloat(0, 75);
  await expect.poll(thresholds).toEqual([ai[0]]);

  // Step 3: the output of the command is the one that is written.
  const on = await operator.requestCommand(await device('do-5'), 'switchable.switchOn');
  expect((await operator.commandIn(on, ['verified', 'failed', 'timedOut'])).state).toBe('verified');
  expect(io.writes.map(({ coil, on }) => ({ coil, on }))).toEqual([{ coil: 4, on: true }]);

  // Step 4: the pulse is as long as the operator said, and the command ends with it.
  const pulse = await operator.requestCommand(await device('do-6'), 'pulse.pulse', { duration: 'PT2S' });
  await expect.poll(() => io.coils.get(5)).toBe(true);
  expect((await operator.command(pulse)).state, 'the output is on, the command not over').toBe('dispatched');
  const ended = await operator.commandIn(pulse, ['succeeded', 'verified', 'failed', 'timedOut']);
  expect(ended.state).toMatch(/succeeded|verified/);
  const [first, second, ...more] = io.writes.filter((write) => write.coil === 5);
  expect([first?.on, second?.on, more.length]).toEqual([true, false, 0]);
  expect(second!.at - first!.at).toBeGreaterThanOrEqual(1_950);
  expect(io.coils.get(4), 'the other output is as it was').toBe(true);

  // Step 5: the unit does not have the registers of AI 4 any more; the others are read on.
  analog.missing.add(6);
  const quality = async (id: string) => (await admin.state(id)).properties['measurement.value']?.quality;
  await expect.poll(() => quality(ai[3]!)).toBe('bad');
  [75, 31, 32].forEach((next, n) => analog.setFloat(n * 2, next));
  await expect.poll(() => Promise.all(ai.slice(0, 3).map(value))).toEqual([75, 31, 32]);
  expect(await Promise.all(ai.slice(0, 3).map(quality))).toEqual(['good', 'good', 'good']);
  await expect.poll(() => admin.connectionState(connectionName)).toBe('degraded');
  expect(JSON.stringify((await admin.connection(connectionName)).status.reason)).toContain('addressesRefused');
});
