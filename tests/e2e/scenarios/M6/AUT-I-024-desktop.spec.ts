/**
 * AUT-I-024 — a person starts an automation by hand, answers its questions, pauses it and lets it go on, and ends another
 * run (spec AUT §7.4, §7.5, §10): everything comes on the page by itself.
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

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm1-basic.json' });
});

test.afterEach(async () => {
  if (desktop) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors).toEqual([]);
});

/** An automation that opens a door after a question, and asks two more. */
async function publishGate(admin: ApiDriver): Promise<void> {
  const robot = crypto.randomUUID();
  await admin.publish('A user for the automation', [
    {
      ref: { type: 'identity.user', id: robot },
      operation: 'create',
      content: { login: 'night-robot', displayName: 'Night robot', kind: 'script', authSource: 'none' },
    },
  ]);
  await admin.grant('night-robot', ['operate.devices.view', 'commands.openable.open']);
  const users = await admin.get<{ items: { id: string; login: string }[] }>('/api/v1/users?limit=100');
  const doors = await admin.get<{ items: { id: string }[] }>('/api/v1/devices?type=ac.door&limit=1');
  const ask = (id: string, kind: string, text: string, options?: readonly [string, string][]) => ({
    id,
    type: 'askOperator',
    audience: { users: users.items.filter((user) => user.login === adminLogin).map((user) => user.id) },
    kind,
    timeout: 'PT5M',
    text: { default: text },
    ...(options === undefined ? {} : { options: options.map(([key, label]) => ({ key, label: { default: label } })) }),
  });
  await admin.publish('The automation', [
    {
      ref: { type: 'automations.automation', id: crypto.randomUUID() },
      operation: 'create',
      content: {
        key: 'gate',
        name: { default: 'Open the gate' },
        enabled: true,
        identity: robot,
        trigger: {
          kind: 'manual',
          parameters: [
            { name: 'gate', type: 'string', required: true },
            { name: 'minutes', type: 'int', required: false },
          ],
        },
        concurrency: { policy: 'skipIfRunning' },
        nodes: [
          ask('sure', 'confirm', 'Open the gate now?'),
          {
            id: 'open',
            type: 'command',
            target: { deviceId: doors.items[0]?.id },
            command: 'openable.open',
            arguments: {},
          },
          ask('which', 'choose', 'Which way?', [
            ['in', 'Inwards'],
            ['out', 'Outwards'],
          ]),
          ask('why', 'text', 'Why was it opened?'),
          { id: 'end', type: 'end', message: 'The gate was opened' },
        ],
        edges: [
          { from: 'sure', to: 'open' },
          { from: 'open', to: 'which' },
          { from: 'which', to: 'why' },
          { from: 'why', to: 'end' },
        ],
      },
    },
  ]);
}

test('AUT-I-024 a run is started, answered, paused and ended by hand on the page of the automations', async () => {
  test.setTimeout(180_000);
  await publishGate(await ApiDriver.signIn(adminLogin, adminPassword));
  desktop = await launchDesktop();
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);
  const { page } = desktop;
  const card = page.getByTestId('automation-start');
  const newest = page.getByTestId('automation-run').first();
  const run = page.getByTestId('automation-run-page');
  const question = page.getByTestId('automation-task');
  const start = async (gate: string) => {
    await card.getByRole('button', { name: /^Start/ }).click();
    await card.getByLabel('gate *').fill(gate);
    await card.getByRole('button', { name: 'Start', exact: true }).click();
    await expect(newest).toContainText('Running', { timeout: 15_000 });
  };

  await page.getByRole('navigation', { name: 'Navigator' }).getByRole('button', { name: 'Automations' }).click();
  await start('north');
  await expect(question).toContainText('Open the gate now?', { timeout: 15_000 });

  await newest.getByRole('link').click();
  await run.getByRole('button', { name: 'Pause' }).click();
  await expect(run.getByRole('status').first()).toHaveText('Paused', { timeout: 10_000 });
  await run.getByRole('button', { name: 'Go on' }).click();
  await expect(run.getByRole('status').first()).toHaveText('Running', { timeout: 10_000 });

  // The top bar leads back to what waits.
  await page.getByRole('link', { name: '1 question waits' }).click();
  await question.getByRole('button', { name: 'Yes' }).click();
  await expect(question).toContainText('Which way?', { timeout: 20_000 });
  await question.getByRole('button', { name: 'Outwards' }).click();
  await expect(question).toContainText('Why was it opened?', { timeout: 20_000 });
  await question.getByRole('textbox').fill('A delivery');
  await question.getByRole('button', { name: 'Send' }).click();
  await expect(page.getByText('No automation asks you anything now.')).toBeVisible({ timeout: 15_000 });
  await expect(newest).toContainText('Done', { timeout: 15_000 });
  await expect(newest).toContainText('The gate was opened');

  await start('south');
  await newest.getByRole('link').click();
  await run.getByRole('button', { name: 'End the run' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'End the run' }).click();
  await expect(run.getByRole('status').first()).toHaveText('Ended early', { timeout: 10_000 });
  await run.getByRole('link', { name: 'All runs' }).click();
  await expect(page.getByTestId('automation-run')).toHaveCount(2);
  await page.getByLabel('Status', { exact: true }).selectOption('succeeded');
  await expect(page.getByTestId('automation-run')).toHaveCount(1);
  await expect(newest).toContainText('Done');
});
