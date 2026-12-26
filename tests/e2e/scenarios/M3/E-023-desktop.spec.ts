/**
 * E-023 — Soft lock, concurrent drafts and merge (Architecture/tests/e2e-scenarios.md §4).
 * Two people, each at a desktop of their own, change the same door: one at a time (CFG §9), each in a draft of their
 * own, different fields first (merged by the server), then the same field (the second one decides).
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

interface Door {
  displayName: string;
  locationId: string;
  tags: string[];
}

test('E-023 soft lock, concurrent drafts and merge', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  const buildingA = await admin.locationNamed('Building A');
  const { id } = await admin.device('door-0005', 30_000, buildingA.id);
  const door = () => admin.get<Door>(`/api/v1/devices/${id}`);
  const open = async (page: Page) => {
    await openSection(page, 'Devices');
    await page.getByRole('searchbox', { name: 'Search devices' }).fill('Door 0005');
    await page.locator(`a[href*="/config/devices/${id}"]`).first().click();
    await expect(editorOf(page)).toBeVisible();
  };

  for (const login of ['config1', 'config2']) {
    desktops.push(await openConfiguration(node, login));
  }
  const [one, two] = desktops.map((desktop) => desktop.page) as [Page, Page];
  await newDraft(one, 'D1');
  await newDraft(two, 'D2');

  // Step 1: config1 opens the door in D1 and holds its lock.
  await open(one);
  const save = (page: Page) => editorOf(page).getByRole('button', { name: 'Save' });
  await expect(editorOf(one).getByLabel('Public area')).toBeEnabled();
  await expect(editorOf(one).getByTestId('lock-banner')).toHaveCount(0);

  // Step 2: config2 sees who edits it, may read it and not change it, nor take it over (no `config.locks.break`).
  await open(two);
  const banner = editorOf(two).getByTestId('lock-banner');
  await expect(banner).toContainText(/Being edited by \W*Configurator One\W* since/);
  await expect(banner.getByRole('button')).toHaveCount(0);
  await expect(editorOf(two).getByLabel('Default name')).toBeDisabled();

  // Step 3: config1 changes the tags, saves into D1 and closes the editor: the door is free for config2.
  await editorOf(one).getByLabel('Public area').check();
  await save(one).click();
  await expect(one.getByTestId('draft-bar')).toContainText('1 change');
  await openSection(one, 'Drafts');
  await expect(banner).toHaveCount(0, { timeout: 30_000 });
  await expect(editorOf(two).getByLabel('Default name')).toBeEnabled();

  // Step 4: config2 changes the name in D2, on the version that is live: D1 is not published yet.
  await editorOf(two).getByLabel('Default name').fill('Back door');
  await save(two).click();
  await expect(two.getByTestId('draft-bar')).toContainText('1 change');
  await openSection(two, 'Drafts');
  expect((await door()).displayName).toBe('Door 0005');

  // Step 5: both publish. Different fields: config2 takes the other change over without a question, and both are live.
  await publishDraft(one, 'Public door');
  await publishDraft(two, 'Back door', async () => {});
  const merged = await door();
  expect(merged.displayName).toBe('Back door');
  expect(merged.tags).toHaveLength(1);

  // Step 6: both move the door, one after the other. The second one to publish sees base, live and mine, and decides.
  const [buildingB, buildingC] = [await admin.locationNamed('Building B'), await admin.locationNamed('Building C')];
  for (const [page, draft, target] of [
    [one, 'D3', buildingB.id],
    [two, 'D4', buildingC.id],
  ] as const) {
    await newDraft(page, draft);
    await open(page);
    await editorOf(page).getByLabel('Location').selectOption(target);
    await save(page).click();
    await expect(page.getByTestId('draft-bar')).toContainText('1 change');
    await openSection(page, 'Drafts');
  }
  await publishDraft(one, 'To building B');
  expect((await door()).locationId).toBe(buildingB.id);

  await publishDraft(two, 'To building C', async () => {
    const row = two.getByTestId('conflict-resolver').getByTestId('conflict-row');
    await expect(row).toHaveCount(1);
    await expect(row).toHaveAttribute('data-path', '/locationId');
    // The person chooses between names.
    for (const location of ['Building A', 'Building B', 'Building C']) {
      await expect(row).toContainText(location);
    }
    await row.getByRole('radio', { name: /Keep mine for/ }).check();
    await two.getByTestId('conflict-resolver').getByRole('button', { name: 'Apply' }).click();
  });
  const moved = await door();
  expect(moved.locationId).toBe(buildingC.id);
  expect(moved.displayName).toBe('Back door');
  expect(moved.tags).toHaveLength(1);
});

function editorOf(page: Page) {
  return page.getByTestId('object-editor');
}
