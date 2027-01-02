/**
 * E-032 — MQTT sensors discovered dynamically (Architecture/tests/e2e-scenarios.md §5).
 * The broker is a real Mosquitto that keeps its sessions on disk; the sensors send from a container of their own. An administrator adds the
 * connection in the wizard and takes over what it found; an operator sees the value of a silent sensor marked.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  mqtt,
  openConfiguration,
  openDevice,
  openLocation,
  openSection,
  readEventLog,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const connectionName = 'Sensors';
const path = 'measurement.value';
const buildings = ['Building A', 'Building B'];
const sensors = Array.from({ length: 50 }, (_, n) => ({
  id: `t-${String(n + 1).padStart(2, '0')}`,
  building: buildings[n % 2]!,
}));
const topicOf = (sensor: (typeof sensors)[number]) => `site/${sensor.building}/${sensor.id}/temperature`;
/** The first sends all the time, the second once 45 °C and nothing after, the third while the broker restarts. */
const [steady, hot, flowing] = sensors as [
  (typeof sensors)[number],
  (typeof sensors)[number],
  (typeof sensors)[number],
];

let node: RunningNode;
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  await mqtt.start();
  node = await startNode({ seed: 'm3-site.json' });
});

test.afterEach(async () => {
  await reportFailure(desktops[0], node);
  await Promise.all(desktops.map((desktop) => desktop.close()));
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  await mqtt.remove();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('E-032 MQTT sensors discovered dynamically', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const ours = new Set<string | null>(sensors.map((sensor) => sensor.id));
  const added = async () => (await admin.devices()).filter((device) => ours.has(device.nativeId));

  // Step 1: the test listens for some seconds and says what it heard.
  await mqtt.keepSending(topicOf(steady), '21.5');
  const desktop = await openConfiguration(node, adminLogin);
  desktops.push(desktop);
  const { page } = desktop;
  const next = () => page.getByRole('button', { name: 'Next', exact: true }).click();
  await openSection(page, 'Integrations');
  await page.getByRole('link', { name: 'New connection' }).click();
  await page.getByTestId('connector-choices').getByRole('button', { name: /MQTT/ }).click();
  await next();
  await page.getByLabel('Broker host').fill('127.0.0.1');
  await page.getByLabel('Port', { exact: true }).fill(String(mqtt.port));
  await page.getByLabel('Allow plain TCP').check();
  await page.getByLabel('Use TLS').uncheck();
  await page.getByLabel('Mapping rules').fill(
    JSON.stringify([
      {
        id: 'temperature',
        topic: 'site/{building}/{deviceId}/temperature',
        device: {
          nativeId: '{deviceId}',
          type: 'generic.analog-input',
          locationHint: '{building}',
          attributes: { unit: '°C', alarmAbove: 40 },
        },
        payload: { format: 'number' },
        property: path,
        staleAfter: 'PT10S',
      },
    ]),
  );
  await next();
  await page.getByRole('button', { name: 'Test the connection' }).click();
  const result = page.getByTestId('test-result');
  await expect(result).toContainText(/Received in \W*5\W* seconds: \W*[2-9]\W* messages on \W*1\W* topic\./, {
    timeout: 15_000,
  });
  await next();
  const placement = page.getByTestId('wizard-placement');
  await placement.getByRole('textbox').first().fill(connectionName);
  await placement.getByRole('combobox', { name: 'Default location' }).selectOption({ label: 'HQ' });
  await page.getByRole('button', { name: 'Create and start' }).click();
  await page.getByRole('link', { name: 'Finish without importing' }).click({ timeout: 30_000 });
  await expect.poll(() => admin.connectionState(connectionName), { timeout: 30_000 }).toBe('connected');

  // Step 2: fifty sensors in two buildings. The system says where they are; they are put there because the administrator wants it.
  await mqtt.send(sensors.map((sensor) => ({ topic: topicOf(sensor), payload: '20' })));
  const { id: connection } = await admin.connection(connectionName);
  const found = async () =>
    (await admin.get<{ items: unknown[] }>(`/api/v1/connections/${connection}/discovered?limit=200`)).items.length;
  await expect.poll(found, { timeout: 15_000 }).toBe(50);
  expect(await added(), 'nothing is imported by itself').toEqual([]);
  await page.getByRole('button', { name: 'Compare the devices now' }).click();
  await page.getByRole('button', { name: /^Review/ }).click();
  const review = page.getByTestId('discovery-review');
  await expect(review.getByText(/Suggested by the system: \W*HQ › Building A/).first()).toBeVisible();
  await review.getByRole('button', { name: 'Select all' }).click();
  await review.getByRole('button', { name: /^Use the suggested locations for \W*50\W* devices$/ }).click();
  await expect(review.getByText('Suggested by the system')).toHaveCount(0);
  await review.getByRole('button', { name: /^Import \W*50\W* devices$/ }).click();
  await expect(review.getByTestId('import-summary')).toContainText(/\W*50\W* of \W*50\W* devices imported\./);
  const placed = new Map((await added()).map((device) => [device.nativeId, device]));
  const places = new Map<string, string>();
  for (const building of buildings) {
    places.set(building, (await admin.locationNamed(building)).id);
  }
  expect([...placed.values()].map((device) => [device.nativeId, device.locationId]).sort()).toEqual(
    sensors.map((sensor) => [sensor.id, places.get(sensor.building)]),
  );
  const idOf = (sensor: { id: string }) => placed.get(sensor.id)!.id;

  // Step 3: 45 °C is over the limit that the rule gives its devices.
  const thresholds = async () =>
    (await admin.alarms()).filter((alarm) => alarm.ruleKey === 'std.analog.threshold').map((alarm) => alarm.device);
  const value = async (sensor: { id: string }) => {
    const state = (await admin.state(idOf(sensor))).properties[path];
    return [(state?.value as { v: unknown } | undefined)?.v, state?.quality];
  };
  await expect.poll(async () => (await value(steady))[1], { timeout: 15_000 }).toBe('good');
  expect(await thresholds(), 'under the limit').toEqual([]);
  await mqtt.send([{ topic: topicOf(hot), payload: '45' }]);
  await expect.poll(thresholds, { timeout: 10_000 }).toEqual([idOf(hot)]);

  // Step 4: it is silent from now on. Its last value stays, marked; the one that goes on sending has no mark.
  await expect.poll(async () => (await value(hot))[1], { timeout: 20_000 }).toBe('uncertain');
  expect(Number((await value(hot))[0])).toBe(45);
  expect((await value(steady))[1]).toBe('good');
  const operator = await launchDesktop();
  desktops.push(operator);
  await operator.addSite(node.url);
  await operator.signIn(adminLogin, adminPassword);
  const { page: console } = operator;
  await console.getByRole('radio', { name: 'Operation' }).click();
  await openLocation(console, ['HQ', hot.building]);
  await openDevice(console, hot.id);
  const shown = console.getByRole('main');
  await expect(shown).toContainText('45');
  await expect(shown.getByTestId('quality-marker')).toBeVisible();
  await openLocation(console, ['HQ', steady.building]);
  await openDevice(console, steady.id);
  await expect(shown).toContainText('21.5');
  await expect(shown.getByTestId('quality-marker')).toHaveCount(0);

  // Step 5: the broker restarts while a sensor sends. What the broker took while the node was away waits for it.
  const sent = Array.from({ length: 60 }, (_, n) => String(21 + n / 10));
  const send = (values: string[]) => mqtt.send(values.map((payload) => ({ topic: topicOf(flowing), payload })));
  const sending = send(sent.slice(0, 30));
  const arrived = async () =>
    (await readEventLog())
      .filter((record) => record.kind === 'property' && record.envelope['dev'] === idOf(flowing))
      .map((record) => record.envelope['body'] as { path: string; value: { v: unknown } | null })
      .filter((body) => body.path === path)
      .map((body) => Number(body.value?.v))
      // A message can come twice (QoS 1); and the value before the first one is that of step 2.
      .filter((each, n, all) => each !== 20 && each !== all[n - 1]);
  await expect.poll(async () => (await arrived()).length).toBeGreaterThan(0);
  await mqtt.stopBroker();
  // The node tries again after 1, 2, 4 s. The sensor does so all the time, and is there first.
  await expect.poll(() => admin.connectionState(connectionName), { timeout: 15_000 }).not.toBe('connected');
  const rest = sending.then(() => send(sent.slice(30)));
  await mqtt.startBroker();
  await rest;
  await expect.poll(async () => (await arrived()).at(-1), { timeout: 30_000 }).toBe(Number(sent.at(-1)));
  expect(await arrived()).toEqual(sent.map(Number));
  await expect.poll(() => admin.connectionState(connectionName)).toBe('connected');
});
