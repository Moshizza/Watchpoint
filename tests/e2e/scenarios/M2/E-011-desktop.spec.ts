/**
 * E-011 — Open door command with verification (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site; the operator opens door-0002 from its device page (Commands tab). The simulator opens the door after
 * its command latency (C-SIM §6.4), so the command is verified by the door's position (CMD §7).
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  issues,
  knownIssue,
  launchDesktop,
  openDevice,
  openLocation,
  operatorLogin,
  operatorPassword,
  recordCommandStates,
  sendCommandFromPage,
  startNode,
  type Command,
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

/** The inline states in lifecycle order (UIO §10.1: Sending… → Queued → Sent → Succeeded ✓ → Verified ✓✓). */
const lifecycle = ['requested', 'queued', 'dispatched', 'succeeded', 'verified'];

test('E-011 open door command with verification', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const operator = await admin.user(operatorLogin);
  const door = await admin.device('door-0002');

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  await openLocation(page, ['HQ', 'Building A', 'Floor 0']);
  await openDevice(page, 'Door 0002');
  await page.getByRole('tab', { name: 'Commands' }).click();

  // Step 1: "Open" is sensitive → confirmation; inline status Sending → Queued → Sent → Succeeded → Verified in 5 s.
  const open = page.getByTestId('command-openable.open');
  await expect(open.getByTestId('command-button')).toHaveAttribute('data-risk', 'sensitive');
  const seen = await recordCommandStates(page, 'command-openable.open');
  const sentAt = await sendCommandFromPage(page, open, { confirm: true });
  await expect(open.getByTestId('command-status').last()).toHaveAttribute('data-state', 'verified', { timeout: 5_000 });
  expect(Date.now() - sentAt, 'verified within 5 s').toBeLessThan(5_000);
  await expect(open.getByTestId('command-status').last()).toContainText('Verified');
  // The live topic may coalesce fast transitions: every state shown is a lifecycle state, in lifecycle order.
  const states = await seen();
  expect(states.at(-1)).toBe('verified');
  const order = states.map((state) => lifecycle.indexOf(state));
  expect(order, `states shown: ${states.join(' → ')}`).not.toContain(-1);
  expect([...order].sort((a, b) => a - b)).toEqual(order);

  const [command] = (await admin.get<{ items: Command[] }>(`/api/v1/commands?device=${door.id}`)).items;
  expect(command).toBeDefined();
  expect(command).toMatchObject({ command: 'openable.open', state: 'verified', failure: null });
  expect(command!.issuer.userId).toBe(operator.id);
  const times = [
    command!.requestedAt,
    command!.queuedAt,
    command!.dispatchedAt,
    command!.completedAt,
    command!.verifiedAt,
  ];
  expect(times, 'every lifecycle time set').not.toContain(null);
  const millis = times.map((time) => Date.parse(time!));
  expect(
    [...millis].sort((a, b) => a - b),
    'lifecycle times in order',
  ).toEqual(millis);

  // Step 2: the command journal → entry with issuer, duration, verified.
  // The shell has no menu entry for the journals yet: opened as a notification would.
  await desktop.navigate('/commands');
  const entry = page
    .getByTestId('command-journal')
    .locator(`[data-testid="journal-row"][data-command="${command!.id}"]`);
  await expect(entry).toBeVisible();
  await expect(entry.getByTestId('command-status')).toHaveAttribute('data-state', 'verified');
  await expect(entry).toContainText('Open');
  await expect(entry.locator('td').last(), 'duration').toHaveText(/\d/);
  // Device and issuer by name: the journal shows their ids (no name lookup wired; the operator cannot read user names).
  if (knownIssue(issues.names)) {
    await expect(entry).toContainText('Door 0002');
    await expect(entry).toContainText('Operator');
  } else {
    await expect(entry).toContainText(door.id);
    await expect(entry).toContainText(operator.id);
  }

  // Step 3: GET /history/commands?device=… (after the HIS lag) → the same command with its timestamps. Not served
  // yet (HIS §8 history endpoints); the recent cache above answers until then.
  if (knownIssue(issues.historyEndpoints)) {
    await expect
      .poll(
        async () => {
          const page: { items: Command[] } = await admin.get(`/api/v1/history/commands?device=${door.id}`);
          return page.items.map((item) => [item.id, item.state, item.verifiedAt]);
        },
        { timeout: 30_000 },
      )
      .toEqual([[command!.id, 'verified', command!.verifiedAt]]);
  }
});
