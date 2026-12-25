/**
 * E-042 — Scheduled shift report (Architecture/tests/e2e-scenarios.md §6). A manager has the shift report made at the end of a
 * calendar period, which comes by itself; then loses a right that the report needs.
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

const manager = { login: 'mgr', name: 'Maya Manager', password: 'E2e-Mailbox-Quay-7!', email: 'mgr@site.test' };
const rights = [
  'reports.run',
  'reports.schedule',
  'reports.schedule.manage',
  'alarms.view',
  'operate.events.view',
  'operate.devices.view',
];
const minute = 60_000;

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  await clearMail();
  node = await startNode({ seed: 'm2-site.json', settings: { Notifications: { PublicWebUrl: nodeUrl } } });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** A zone of whole hours where it is about noon now, so that no day ends during the scenario. */
function noonZone(now: Date): { name: string; offset: number } {
  const offset = 12 - now.getUTCHours();
  return { name: offset === 0 ? 'Etc/GMT' : `Etc/GMT${offset > 0 ? '-' : '+'}${Math.abs(offset)}`, offset };
}

/** A shift that ends at `end` and the next one a minute later, as a calendar in the zone. */
function shifts(end: Date, zone: { name: string; offset: number }) {
  const local = (time: number) => new Date(time + zone.offset * 60 * minute);
  const clock = (time: number) => local(time).toISOString().slice(11, 16);
  const weekday = ['sunday', 'monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday'][
    local(end.getTime()).getUTCDay()
  ]!;
  const at = end.getTime();
  return {
    key: 'day-shift',
    name: { default: 'Day shift', translations: {} },
    timeZone: zone.name,
    weekly: {
      [weekday]: [
        { start: clock(at - 60 * minute), end: clock(at) },
        { start: clock(at + minute), end: clock(at + 2 * minute) },
      ],
    },
    exceptions: [],
    holidaySets: [],
  };
}

interface Schedule {
  id: string;
  enabled: boolean;
  problemCode: string | null;
}

test('E-042 the shift report comes at the end of the shift', async () => {
  // Up to four minutes are spent waiting for the periods to end.
  test.setTimeout(8 * minute);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await admin.post('/api/v1/notification-channels', { document: testMailChannel });
  const contact = await admin.post<{ id: string }>('/api/v1/notification-contacts', {
    name: 'Security company',
    email: 'company@site.test',
    language: 'en',
  });
  await admin.post('/api/v1/users', {
    login: manager.login,
    displayName: manager.name,
    password: manager.password,
    email: manager.email,
  });
  await admin.grant(manager.login, rights);
  const mgr = await ApiDriver.signIn(manager.login, manager.password);
  await mgr.post('/api/v1/me/contact-verification', { channel: 'email' });
  const code = /\b\d{6}\b/.exec((await mailTo(manager.email, '')).text)?.[0];
  await mgr.post('/api/v1/me/contact-verification/confirm', { channel: 'email', code });
  await clearMail();

  // What happened in the shift: a door was forced.
  const door = await admin.device('door-0001');
  await admin.setSimulatorSettings('Simulator', {
    scenario: JSON.stringify({
      loop: false,
      steps: [
        { at: 'PT1S', device: 'door-0001', set: { 'doorPosition.position': 'forced' } },
        { at: 'PT1S', device: 'door-0001', event: 'doorPosition.forced' },
      ],
    }),
  });
  await expect.poll(async () => (await admin.alarms(door.id)).length, { timeout: 30_000 }).toBeGreaterThan(0);

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(manager.login, manager.password);
  await expect(page.getByRole('group', { name: 'Journals' })).toBeVisible({ timeout: 30_000 });

  // The shift ends at a full minute that leaves the time to fill the form.
  const now = new Date();
  const end = new Date(Math.ceil((now.getTime() + 45_000) / minute) * minute);
  await admin.publish('The shifts', [
    {
      ref: { type: 'scheduling.calendar', id: crypto.randomUUID() },
      operation: 'create',
      content: shifts(end, noonZone(now)),
    },
  ]);

  // Step 1: at the end of the shift, for the shift that ended, with the files.
  await page.getByRole('group', { name: 'Journals' }).getByRole('button', { name: 'Reports' }).click();
  await page.getByRole('link', { name: 'Shift report' }).click();
  await page.getByRole('link', { name: 'Make it on a schedule' }).click();
  const form = page.getByTestId('report-schedule-form');
  await form.getByLabel('Name', { exact: true }).fill('End of the shift');
  const trigger = form.getByTestId('report-trigger');
  await trigger.getByLabel('How often').selectOption({ label: 'By a calendar' });
  await trigger.getByLabel('Calendar').selectOption({ label: 'Day shift' });
  await trigger.getByLabel('When').selectOption({ label: 'A period ends' });
  const parameters = form.getByTestId('report-parameters');
  await parameters
    .getByRole('combobox')
    .first()
    .selectOption({ label: 'The last period of a calendar, such as a shift' });
  await parameters.getByLabel('Calendar').selectOption({ label: 'Day shift' });
  await form.getByRole('checkbox', { name: 'Excel (XLSX)' }).check();
  await form.getByRole('checkbox', { name: 'Send the files by e-mail as well' }).check();
  await form.getByRole('button', { name: 'Save' }).click();
  const schedule = async () => (await mgr.get<{ items: Schedule[] }>('/api/v1/report-schedules')).items[0];
  await expect.poll(async () => (await schedule())?.enabled).toBe(true);
  expect(Date.now(), 'saved before the shift ends').toBeLessThan(end.getTime());

  // A report about the work of persons never goes to an external contact.
  await admin.grant(manager.login, [...rights, 'reports.operators']);
  await expect(
    mgr.raw('POST', '/api/v1/report-schedules', {
      body: {
        name: 'Work',
        template: 'std.operatorPerformance',
        parameters: { range: { relative: 'yesterday' } },
        trigger: { type: 'cron', expression: '0 6 * * *' },
        formats: ['html'],
        recipients: [],
        contacts: [contact.id],
      },
    }),
  ).rejects.toThrow('reports.delivery.personal_data_external');

  // Step 2: it comes by itself, with what happened in the shift.
  const mail = await mailTo(manager.email, 'End of the shift', end.getTime() - Date.now() + 60_000);
  expect(Date.now()).toBeGreaterThanOrEqual(end.getTime());
  expect(mail.attachments.map((name) => name.split('.').at(-1)).sort()).toEqual(['html', 'xlsx']);
  const run = /\/reports\/runs\/([0-9a-f-]{36})/.exec(mail.html)?.[1] ?? '';
  const { outputs } = await mgr.get<{ outputs: { format: string; fileId: string }[] }>(`/api/v1/reports/runs/${run}`);
  const file = outputs.find((o) => o.format === 'html')?.fileId ?? '';
  const html = await (await mgr.raw('GET', `/api/v1/files/${file}/content`)).text();
  expect(html).toContain('Door 0001');
  expect(html).toContain('Door forced');

  // Step 3: without a right that the report needs, the next one is not made; the manager is told, and the schedule stops.
  await admin.grant(
    manager.login,
    rights.filter((right) => right !== 'operate.events.view'),
  );
  const stopped = await mailTo(
    manager.email,
    'Report schedule stopped',
    end.getTime() + 2 * minute - Date.now() + 60_000,
  );
  expect(stopped.subject).toContain('End of the shift');
  expect(await schedule()).toMatchObject({ enabled: false, problemCode: 'reports.schedule.owner_rights' });
  const { items } = await mgr.get<{ items: unknown[] }>('/api/v1/reports/runs');
  expect(items).toHaveLength(1);
  await page.getByRole('link', { name: 'Schedules' }).click();
  await expect(page.getByText('Switched off').first()).toBeVisible();
});
