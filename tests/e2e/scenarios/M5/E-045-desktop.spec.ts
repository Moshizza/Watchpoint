/**
 * E-045 — A report from its template to the mailbox (Architecture/tests/e2e-scenarios.md §6). An administrator changes a
 * copy of a standard template, publishes it, makes the report and schedules it for a user and an external contact.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  clearMail,
  launchDesktop,
  mailTo,
  nodeUrl,
  reportFailure,
  startNode,
  testMailChannel,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const markup = '<img src=x onerror=alert(1)> All doors';
const reader = { login: 'reader', password: 'E2e-Mailbox-Quay-7!', email: 'reader@site.test' };

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  await clearMail();
  node = await startNode({ seed: 'm1-basic.json', settings: { Notifications: { PublicWebUrl: nodeUrl } } });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** The mail server of the site, an external contact, and a user who confirmed the own address. */
async function people(admin: ApiDriver): Promise<ApiDriver> {
  await admin.post('/api/v1/notification-channels', { document: testMailChannel });
  await admin.post('/api/v1/notification-contacts', { name: 'Insurer', email: 'insurer@site.test', language: 'en' });
  await admin.post('/api/v1/users', {
    login: reader.login,
    displayName: 'Night reader',
    password: reader.password,
    email: reader.email,
  });
  await admin.grant(reader.login, ['reports.run', 'alarms.view']);
  const user = await ApiDriver.signIn(reader.login, reader.password);
  await user.post('/api/v1/me/contact-verification', { channel: 'email' });
  const code = /\b\d{6}\b/.exec((await mailTo(reader.email, '')).text)?.[0];
  await user.post('/api/v1/me/contact-verification/confirm', { channel: 'email', code });
  return user;
}

test('E-045 a report from its template to the mailbox', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const user = await people(admin);
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(adminLogin, adminPassword);

  // Step 1: a copy of a standard template in a draft; a heading with HTML in it is a text in the preview.
  await page.getByTestId('side-switch').getByRole('radio', { name: 'Configuration' }).click();
  await page.getByRole('button', { name: 'New draft…' }).click();
  await page.getByLabel('Draft name').fill('Door report');
  await page.getByTestId('draft-picker').getByRole('button', { name: 'Create' }).click();
  await page.getByRole('link', { name: 'Report templates' }).click();
  await page.getByTestId('template-std.alarmStatistics').getByRole('button').click();
  const editor = page.getByTestId('object-editor');
  await expect(editor.getByLabel('Key', { exact: true })).toHaveValue('site.alarmStatistics');
  await editor.getByTestId('localized-default-input').first().fill('Doors of the week');
  await editor.getByLabel('Add', { exact: true }).selectOption({ label: 'Heading' });
  const heading = editor.getByTestId('report-blocks-title1');
  await heading.getByLabel('Text', { exact: true }).fill(markup);
  const preview = page.frameLocator('iframe[sandbox=""]');
  await expect(preview.getByText(markup)).toBeVisible({ timeout: 30_000 });
  await expect(preview.locator('img')).toHaveCount(0);
  await editor.getByRole('button', { name: 'Save' }).click();
  await expect(editor.getByText('Saved in the draft')).toBeVisible();

  // Step 2: published, it is offered to who makes reports.
  await page.getByTestId('draft-bar').getByRole('button', { name: 'Publish…' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Publish', exact: true }).click();
  await expect
    .poll(
      async () =>
        (await admin.get<{ items: { key: string }[] }>('/api/v1/report-templates')).items.some(
          (t) => t.key === 'site.alarmStatistics',
        ),
      { timeout: 30_000 },
    )
    .toBe(true);
  await page.getByRole('dialog').getByText('Close', { exact: true }).click();

  // Step 3: made as HTML and CSV.
  await page.getByTestId('side-switch').getByRole('radio', { name: 'Operation' }).click();
  await page.getByRole('group', { name: 'Journals' }).getByRole('button', { name: 'Reports' }).click();
  await page.getByRole('link', { name: 'Doors of the week' }).click();
  await page.getByRole('checkbox', { name: 'CSV', exact: true }).check();
  await page.getByRole('button', { name: 'Make the report' }).click();
  const made = page.getByTestId('report-made');
  await expect(made.getByTestId('report-file-csv')).toBeVisible({ timeout: 60_000 });
  const { items } = await admin.get<{ items: { outputs: { format: string; fileId: string }[] }[] }>(
    '/api/v1/reports/runs',
  );
  const file = items[0]?.outputs.find((o) => o.format === 'html')?.fileId ?? '';
  const html = await (await admin.raw('GET', `/api/v1/files/${file}/content`)).text();
  expect(html).toContain('&lt;img src=x onerror=alert(1)&gt; All doors');
  expect(html).not.toContain('<img');

  // Step 4: every day for a user and an external contact; made now.
  await page.getByRole('link', { name: 'Make it on a schedule' }).click();
  const form = page.getByTestId('report-schedule-form');
  await form.getByLabel('Name', { exact: true }).fill('Doors every day');
  const recipients = form.getByTestId('report-recipients');
  await recipients.getByRole('button', { name: /^Remove / }).click();
  for (const name of ['Night reader', 'Insurer']) {
    await recipients.getByRole('searchbox').fill(name);
    await recipients.getByRole('button', { name: new RegExp(`^${name}`) }).click();
  }
  await form.getByRole('button', { name: 'Save' }).click();
  await page.getByRole('button', { name: 'Make it now' }).click();

  const outside = await mailTo('insurer@site.test', 'Doors every day');
  expect(outside.attachments).toHaveLength(1);
  expect(outside.html).not.toContain('href');
  const own = await mailTo(reader.email, 'Doors every day');
  expect(own.attachments).toEqual([]);
  const run = /\/reports\/runs\/([0-9a-f-]{36})/.exec(own.html)?.[1] ?? '';

  // Step 5: the link is of a report the user has, and the only one.
  const mine = await user.get<{ items: { id: string; status: string }[] }>('/api/v1/reports/runs');
  expect(mine.items).toEqual([expect.objectContaining({ id: run, status: 'succeeded' })]);
});
