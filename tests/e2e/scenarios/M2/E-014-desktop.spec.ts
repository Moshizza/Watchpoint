/**
 * E-014 — Delayed alarm and escalation (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site; the admin creates rule "Analog high" through the API (ALM §4, §8), then the timeline is replaced
 * (C-SIM §6.5): ana-0001 at 35 from +5 s to +10 s (shorter than the start delay), then at 35 from +20 s to +35 s.
 * The rule raises at about +30 s and escalates, unacknowledged, at about +60 s. The operator watches the console.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  deadline,
  grantOperator,
  launchDesktop,
  operatorLogin,
  operatorPassword,
  startNode,
  type Desktop,
  type RunningNode,
  reportFailure,
  unexpectedM2Errors,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = node ? await unexpectedM2Errors(node) : [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const timeline = {
  steps: [
    { at: 'PT5S', device: 'ana-0001', set: { 'measurement.value': 35 } },
    { at: 'PT10S', device: 'ana-0001', set: { 'measurement.value': 21 } },
    { at: 'PT20S', device: 'ana-0001', set: { 'measurement.value': 35 } },
    { at: 'PT35S', device: 'ana-0001', set: { 'measurement.value': 21 } },
  ],
};

test('E-014 delayed alarm and escalation', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const analog = await admin.device('ana-0001');

  // Step 1: rule "Analog high" (OnState value > 30, StartDelay PT10S, escalation NotAcknowledged after PT30S →
  // priority 50 with the louder sound) validates and is saved.
  // The full `AlarmRule` document as the API returns it (ALM §4.1); `id` is required on create.
  const rule = {
    id: crypto.randomUUID(),
    key: 'e2e.analog.high',
    name: { default: 'Analog high', translations: {} },
    enabled: true,
    // The type in the scope too: a devices-only scope compiles against every type of the registry (#279).
    scope: { devices: [analog.id], types: ['generic.analog-input'], system: false },
    trigger: { type: 'state', condition: 'device.measurement.value > 30' },
    priority: 300,
    startDelay: 'PT10S',
    endDelay: 'PT0S',
    lifecycle: {
      acknowledgeRequired: true,
      reportRequired: false,
      autoCloseWhenResolvedAndAcknowledged: true,
      allowCloseWhileActive: false,
      repeat: 'counter',
      maxShelve: null,
    },
    actions: [],
    escalation: [
      {
        after: 'PT30S',
        when: 'notAcknowledged',
        raisePriorityTo: 50,
        notifyGroups: [],
        louderSound: true,
        repeatCountThreshold: null,
      },
    ],
    version: 0,
  };
  // Raw requests: a refusal shows its problem details in the report.
  const validation: unknown = await (await admin.raw('POST', '/api/v1/alarm-rules/validate', { body: rule })).json();
  expect(validation).toEqual({ valid: true, problems: [] });
  await admin.raw('POST', '/api/v1/alarm-rules', { body: rule });

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  const console_ = page.getByTestId('alarm-console');
  await expect(console_).toBeVisible({ timeout: 30_000 });

  const zero = await admin.setSimulatorSettings('Simulator', { failures: [], scenario: JSON.stringify(timeline) });
  const ours = async () => (await admin.alarms(analog.id)).filter((alarm) => alarm.ruleKey === rule.key);

  // Step 2: 35 for 5 s then back to 21 → no alarm (the start delay is not reached).
  await expect
    .poll(() => admin.property(analog.id, 'measurement.value'), {
      timeout: deadline(zero.notAfter + 5_000, 3_000),
    })
    .toBe(35);
  await expect
    .poll(() => admin.property(analog.id, 'measurement.value'), {
      timeout: deadline(zero.notAfter + 10_000, 3_000),
    })
    .toBe(21);
  // One bounded settle wait past the delay the first excursion would have needed (+5 s + 10 s).
  await page.waitForTimeout(Math.max(0, zero.notAfter + 17_000 - Date.now()));
  expect(await ours(), 'no alarm from the short excursion').toEqual([]);

  // Step 3: 35 for 15 s → raised 10 s after the value crossed (+30 s); 30 s later, unacknowledged → Critical (50),
  // escalation in the timeline, louder sound flag.
  await expect.poll(async () => (await ours()).length, { timeout: deadline(zero.notAfter + 30_000, 5_000) }).toBe(1);
  const [raised] = await ours();
  expect(Date.parse(raised!.raisedAt), 'not before the start delay').toBeGreaterThanOrEqual(
    zero.notBefore + 30_000 - 500,
  );
  expect(raised).toMatchObject({ priority: 300, escalationLevel: 0, louderSound: false });
  const row = console_.getByTestId('alarm-row').filter({ hasText: 'Analog high' });
  await expect(row).toHaveCount(1);

  await expect
    .poll(async () => (await ours())[0]?.priority, { timeout: deadline(Date.parse(raised!.raisedAt) + 30_000, 5_000) })
    .toBe(50);
  const [escalated] = await ours();
  expect(escalated).toMatchObject({ band: 'critical', escalationLevel: 1, louderSound: true });
  expect(escalated!.acknowledgedAt).toBeNull();
  // The alarm is read from the live state, its timeline from the history, which is written a moment later, record by record.
  let history: Awaited<ReturnType<typeof admin.alarm>>['timeline'] = [];
  await expect
    .poll(
      async () => {
        history = (await admin.alarm(escalated!.id)).timeline;
        return history.map((entry) => entry.kind);
      },
      { timeout: 10_000 },
    )
    .toContain('alarm.escalated');
  const escalation = history.find((entry) => entry.kind === 'alarm.escalated')!;
  expect(
    Date.parse(escalation.time) - Date.parse(raised!.raisedAt),
    'escalated 30 s after raising',
  ).toBeGreaterThanOrEqual(30_000 - 500);
  await expect(row.getByTestId('alarm-band')).toHaveText('Critical');
});
