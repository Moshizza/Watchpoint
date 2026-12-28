/**
 * AUT-I-026 — the test panel of the automation editor: an event of the past starts a test of what stands in the editor, the
 * result and the steps show what would have happened, and nothing happens (spec AUT §8, §9).
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  newDraft,
  openSection,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  node = await startNode({ seed: 'm1-sim-scenario.json' });
});

test.afterEach(async () => {
  if (desktop !== undefined) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

test('AUT-I-026 an event of the past tests an automation, and nothing happens', async () => {
  test.setTimeout(240_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const [robot, automation] = [crypto.randomUUID(), crypto.randomUUID()];
  await admin.publish('A user for the automation', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.grant('night-robot', ['operate.devices.view', 'alarms.view', 'commands.doorMode.setMode']);
  // Switched off: only a test can go through it.
  await admin.publish('The automation', [
    {
      ref: { type: 'automations.automation', id: automation },
      operation: 'create',
      content: {
        key: 'forced',
        name: { default: 'Forced door' },
        enabled: false,
        identity: robot,
        trigger: { kind: 'event', events: ['doorPosition.forced'], scope: { types: ['ac.door'] } },
        concurrency: { policy: 'parallel' },
        nodes: [
          { id: 'pause', type: 'wait', duration: 'PT1M' },
          { id: 'tell', type: 'raiseAlarm', text: '{{trigger.deviceName}} forced', priority: 200 },
          {
            id: 'ask',
            type: 'askOperator',
            kind: 'confirm',
            text: { default: 'Lock it?' },
            audience: { users: [robot] },
            timeout: 'PT5M',
            default: 'no',
          },
          { id: 'check', type: 'if', condition: "steps.ask.answer == 'yes'" },
          {
            id: 'lock',
            type: 'command',
            target: { deviceId: '{{trigger.device}}' },
            command: 'doorMode.setMode',
            arguments: { mode: 'lockedDown' },
            await: 'completed',
            timeout: 'PT15S',
            onFailure: 'continue',
          },
          { id: 'done', type: 'end', message: 'Seen to' },
        ],
        edges: [
          { from: 'pause', to: 'tell' },
          { from: 'tell', to: 'ask' },
          { from: 'ask', to: 'check' },
          { from: 'check', branch: 'then', to: 'lock' },
          { from: 'check', branch: 'else', to: 'done' },
          { from: 'lock', to: 'done' },
        ],
      },
    },
  ]);

  // The simulator forces a door 40 s after its start: a real event of the past.
  const door = await admin.device('door-0001');
  const zero = await admin.restartSimulator('Simulator');
  const events = () => admin.events(door.id, new Date(zero.notBefore - 60_000), new Date(Date.now() + 60_000));
  await expect
    .poll(async () => (await events()).some((event) => event.kind === 'doorPosition.forced'), { timeout: 90_000 })
    .toBe(true);

  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  await page.getByRole('radio', { name: 'Configuration' }).click();
  await newDraft(page, 'Try it out');
  await openSection(page, 'Automations');
  await page.getByRole('link', { name: 'Forced door', exact: true }).click();
  const panel = page.getByTestId('automation-test');
  const result = page.getByTestId('test-result');
  const run = panel.getByRole('button', { name: 'Test', exact: true });

  // By hand without a device: the service says at the field what is missing.
  await run.click();
  await expect(panel.getByRole('alert')).toBeVisible();
  await expect(panel.getByTestId('field-problems')).toBeVisible();

  // With the event: nobody answers, so the door stays as it is.
  const start = panel.getByRole('combobox', { name: 'Start it with' });
  const sample = start.locator('option').filter({ hasText: 'Door 0001' }).first();
  await start.selectOption((await sample.getAttribute('value')) ?? '');
  await run.click();
  await expect(result).toContainText('Would raise the alarm');
  await expect(result).toContainText('Door 0001 forced');
  await expect(result).toContainText('Seen to');
  await expect(result).not.toContainText('Would send');
  const mark = (id: string) => page.getByTestId(`step-${id}`).getByRole('img', { name: /^Test: step/ });
  await expect(mark('done')).toBeVisible();
  await expect(mark('lock')).toHaveCount(0);

  // Somebody answers yes: the command would go to the door of the event.
  await panel.getByText('What if a step gives something else?').click();
  await panel.getByRole('combobox', { name: /\(ask\)/ }).selectOption({ label: 'Somebody answers yes' });
  await run.click();
  await expect(result).toContainText(/Would send .*Door 0001/);
  await expect(mark('lock')).toBeVisible();
  await page.getByRole('button', { name: 'Drawing', exact: true }).click();
  await expect(page.getByTestId('drawing-canvas').getByRole('img', { name: /^Test: step/ })).toHaveCount(6);

  // Nothing happened: no run, no command to the door, no alarm of the automation.
  const list = async <T>(path: string) => (await admin.get<{ items: T[] }>(path)).items;
  expect(await list('/api/v1/automation-runs')).toEqual([]);
  expect(await list(`/api/v1/commands?device=${door.id}`)).toEqual([]);
  // The alarm of the standard rule for that door is there, so the list is the right one.
  const alarms = JSON.stringify(await admin.get('/api/v1/alarms'));
  expect(alarms).toContain(door.id);
  expect(alarms).not.toContain('Door 0001 forced');
});
