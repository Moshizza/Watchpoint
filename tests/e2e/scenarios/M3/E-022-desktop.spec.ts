/**
 * E-022 — Draft, plain-language validation, publish, rollback (Architecture/tests/e2e-scenarios.md §4).
 * A configurator changes the rule of a forced door in a draft. The mistake in the expression is named and repaired with
 * one click; what is published counts for the next alarm, and rolling back the version brings the old rule back.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  newDraft,
  openConfiguration,
  openSection,
  prepareM3,
  publishDraft,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktops: Desktop[];

test.beforeEach(async () => {
  desktops = [];
  node = await startNode({ seed: 'm3-site.json' });
});

test.afterEach(async () => {
  for (const desktop of desktops) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

interface Rule {
  id: string;
  key: string;
  priority: number;
  condition: string | null;
}

test('E-022 draft, plain-language validation, publish, rollback', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  const door = await admin.device('door-0001', 30_000, (await admin.locationNamed('Building A')).id);
  const rule = async () =>
    (await admin.get<Rule[]>('/api/v1/alarm-rules')).find((candidate) => candidate.key === 'std.ac.door.forced')!;
  /** Plays the timeline of Simulator A again and returns the alarm its forced door raises (at +5 s). */
  const nextAlarm = async () => {
    // Every play raises one alarm, and it stays open until somebody acknowledges it. The one of the play before comes first: the simulator plays
    // since the node started, and on a fast way through the test its door is not forced yet.
    await expect.poll(async () => (await admin.alarms(door.id)).length, { timeout: 15_000 }).toBe(1);
    // An open alarm of the same door would only count one more (ALM §7.2): it ends first, with the door at +25 s.
    for (const open of await admin.alarms(door.id)) {
      const state = async () => (await admin.alarm(open.id)).alarm.state;
      if (open.acknowledgedAt === null) {
        await admin.acknowledge(open.id);
      }
      await expect.poll(state, { timeout: 30_000 }).toMatch(/^(resolved|closed)$/);
      if ((await state()) === 'resolved') {
        await admin.post(`/api/v1/alarms/${open.id}/close`, {});
      }
    }
    await expect.poll(async () => (await admin.alarms(door.id)).length).toBe(0);
    await admin.restartSimulator('Simulator A');
    await expect.poll(async () => (await admin.alarms(door.id)).length, { timeout: 15_000 }).toBe(1);
    return (await admin.alarms(door.id))[0]!;
  };
  expect(await rule()).toMatchObject({ priority: 200, condition: null });

  const desktop = await openConfiguration(node, 'config1');
  desktops.push(desktop);
  const { page } = desktop;
  await newDraft(page, 'Night rules');

  // Step 1: priority Critical and a condition with a mistyped property. The problem is said at the field.
  await openSection(page, 'Alarm rules');
  await page.getByTestId('rules-table').getByRole('link', { name: 'Door forced' }).click();
  const editor = page.getByTestId('object-editor');
  await editor.getByRole('spinbutton', { name: 'Priority value' }).fill('50');
  await expect(editor.getByTestId('priority-band')).toHaveText('Critical');
  const condition = editor.getByTestId('extra-condition');
  // The code editor is loaded when it is first shown: a click before that reaches nothing.
  await condition.locator('.monaco-editor').first().click();
  await expect(condition.locator('.monaco-editor.focused')).toHaveCount(1);
  const problems = condition.getByTestId('cel-problems');
  // The node says which attributes a door has: one that is mistyped is told from one that is there.
  await page.keyboard.insertText('device.attributes.heldOpenAftr == null');
  await expect(problems).toContainText(/Known attributes: \W*heldOpenAfter/);
  await page.keyboard.press('Control+A');
  await page.keyboard.insertText('device.doorPosition.positin == "forced"');
  await expect(problems).toContainText(/There is no property \W*doorPosition\.positin\W* here\./);
  await expect(problems).toContainText(/Did you mean \W*doorPosition\.position\W*\?/);

  // Step 2: one click repairs it.
  await problems.getByRole('button', { name: /Use \W*doorPosition\.position/ }).click();
  await expect(problems.getByRole('listitem')).toHaveCount(0);
  // Typed key by key: every letter stays, and what can come next is offered.
  await condition.locator('.monaco-editor').first().click();
  await page.keyboard.press('Control+A');
  await page.keyboard.type('device.doorPosition.pos');
  await expect(page.locator('.suggest-widget').getByRole('option', { name: /position/ })).toBeVisible();
  await page.keyboard.press('Enter');
  await page.keyboard.type(' == "forced"');
  await expect(problems.getByRole('listitem')).toHaveCount(0);
  await editor.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByTestId('draft-bar')).toContainText('1 change');
  await expect(page.getByTestId('draft-bar')).toContainText('0 errors');

  // Steps 3 and 4: Building C has devices. It cannot be deleted, the way out is offered, and the draft stays as it is.
  await openSection(page, 'Locations');
  await page.getByTestId('locations-tree').getByText('Building C').click();
  await page.getByRole('button', { name: 'Delete', exact: true }).click();
  const refused = page.getByTestId('delete-blocked');
  await expect(refused).toContainText(
    /Building C\W* is not empty \(0 sub-locations, 24 devices\): it cannot be deleted\./,
  );
  await expect(refused.getByRole('button', { name: 'Move contents to parent' })).toBeVisible();
  await expect(page.getByTestId('draft-bar')).toContainText('1 change');

  const version = await publishDraft(page, 'Forced doors at night');
  expect(await rule()).toMatchObject({ priority: 50, condition: 'device.doorPosition.position == "forced"' });
  expect(await nextAlarm()).toMatchObject({ ruleKey: 'std.ac.door.forced', band: 'critical', priority: 50 });

  // Step 5: the version is rolled back with a draft of its own.
  await openSection(page, 'Versions');
  await page
    .getByTestId('versions-list')
    .getByRole('link', { name: String(version), exact: true })
    .click();
  await expect(page.getByTestId('version-detail')).toContainText('Forced doors at night');
  await expect(page.getByTestId('version-detail')).toContainText('Priority');
  await expect(page.getByTestId('version-detail').getByRole('heading')).toContainText('Door forced');
  await page.getByRole('button', { name: 'Roll back' }).click();
  await expect(page.getByTestId('draft-bar')).toContainText('1 change');
  const back = await publishDraft(page, 'As before');
  expect(back).toBe(version + 1);
  expect(await rule()).toMatchObject({ priority: 200, condition: null });
  expect(await nextAlarm()).toMatchObject({ ruleKey: 'std.ac.door.forced', band: 'high', priority: 200 });
  await openSection(page, 'Versions');
  await expect(page.getByTestId('versions-list')).toContainText('Configurator One');

  // The administrator finds both in the audit; what changed is on the page of the version.
  const auditor = await openConfiguration(node, adminLogin);
  desktops.push(auditor);
  await openSection(auditor.page, 'Audit');
  await expectPublished(auditor.page, 'Forced doors at night', version);
  await expectPublished(auditor.page, 'As before', back);
});

async function expectPublished(page: Page, comment: string, version: number): Promise<void> {
  await page.getByTestId('audit-filters').getByLabel('Text').fill(comment);
  await page.getByTestId('audit-filters').getByRole('button', { name: 'Search' }).click();
  await page.getByTestId('audit-grid').getByRole('button', { name: 'Configuration published' }).click();
  const detail = page.getByTestId('audit-detail');
  await expect(detail.getByTestId('audit-reason')).toHaveText(comment);
  await expect(detail.getByTestId('audit-objects')).toContainText('Door forced');
  await expect(detail.getByTestId('json-tree')).toContainText(new RegExp(`version\\W+${version}(?!\\d)`));
  await detail.getByRole('button', { name: 'Close' }).click();
}
