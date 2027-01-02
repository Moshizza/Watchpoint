import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { loc } from '../test-support/fixtures.ts';
import { json, page, problem, renderOperation, type Handler } from '../test-support/harness.tsx';
import { reportsExtension } from './extension.tsx';
import { readRange, readTrigger, writeRange, writeTrigger, type ReportSchedule } from './model.ts';

const localized = (text: string) => ({ default: text, translations: {} });

const template = {
  id: null,
  key: 'std.alarmStatistics',
  name: localized('Alarm statistics'),
  description: localized('How many alarms were raised.'),
  parameters: [
    {
      name: 'range',
      kind: 'timeRange',
      label: localized('Period'),
      default: { relative: 'previousDays:30' },
      required: true,
    },
    { name: 'locations', kind: 'scope', label: localized('Locations') },
  ],
  standard: true,
  version: 1,
};

const run = (id: string, extra: object = {}) => ({
  id,
  template: template.key,
  reader: 'user-1',
  status: 'succeeded',
  queuedAt: '2026-12-25T05:00:00Z',
  finishedAt: '2026-12-25T05:00:09Z',
  outputs: [{ format: 'html', fileId: 'f1', name: 'Alarm statistics.html', size: 10 }],
  ...extra,
});

const schedule: ReportSchedule = {
  id: 's1',
  name: 'Every morning',
  owner: 'user-1',
  template: template.key,
  parameters: { range: { relative: 'yesterday' } },
  trigger: { type: 'cron', expression: '0 6 * * *' },
  formats: ['html'],
  timeZone: 'Europe/Paris',
  recipients: ['user-1'],
  contacts: [],
  attach: false,
  enabled: true,
  nextRunAt: '2026-12-26T05:00:00Z',
  version: 3,
};

const people = [
  { kind: 'user', id: 'user-1', name: 'Administrator' },
  { kind: 'user', id: 'user-2', name: 'Night guard' },
  { kind: 'contact', id: 'c1', name: 'Insurer', hasEmail: true },
  { kind: 'contact', id: 'c2', name: 'Landlord', hasEmail: false },
];

const base: Record<string, Handler> = {
  'GET /api/v1/me/permissions': () => ({ permissions: ['reports.run', 'reports.schedule'] }),
  'GET /api/v1/locations': () => page([loc('a', null, 'Campus'), loc('b', 'a', 'Building B')]),
  'GET /api/v1/servers': () => page([]),
  'GET /api/v1/report-templates': () => ({ items: [template] }),
  'GET /api/v1/report-templates/{key}': () => template,
  'GET /api/v1/report-formats': () => ({
    items: [
      { format: 'html', available: true },
      { format: 'xlsx', available: true },
      { format: 'pdf', available: false, reason: 'not_installed' },
    ],
  }),
  'GET /api/v1/report-calendars': () => ({ items: [{ key: 'night', name: localized('Night shift') }] }),
  'GET /api/v1/reports/runs': () => page([run('r1')]),
  'GET /api/v1/reports/runs/{id}': ({ params }) => run(params['id'] ?? ''),
  'GET /api/v1/report-schedules/recipients': ({ url }) => {
    const ids = url.searchParams.getAll('id');
    const text = (url.searchParams.get('text') ?? '').toLowerCase();
    return page(people.filter((p) => (ids.length === 0 || ids.includes(p.id)) && p.name.toLowerCase().includes(text)));
  },
  'GET /api/v1/report-schedules': () => ({ items: [schedule] }),
  'GET /api/v1/report-schedules/folders': () => ({ items: [] }),
  'GET /api/v1/report-schedules/{id}': () => schedule,
  'GET /api/v1/report-schedules/{id}/runs': () => ({ items: [] }),
};

const open = (path: string, routes: Record<string, Handler> = {}) =>
  renderOperation({
    signedIn: true,
    extensions: [reportsExtension],
    initialEntries: [path],
    routes: { ...base, ...routes },
  });

const manager: Record<string, Handler> = {
  'GET /api/v1/me/permissions': () => ({ permissions: ['reports.run', 'reports.schedule', 'reports.schedule.manage'] }),
};

describe('reports', () => {
  it('RPT-U-056 a report is chosen, shown in a frame that runs nothing, and made', async () => {
    const user = userEvent.setup();
    const h = await open('/', {
      'POST /api/v1/reports/preview': () => ({ html: '<!DOCTYPE html><p>Seven alarms</p>' }),
      'POST /api/v1/reports/runs': () => json({ jobId: 'j1', status: 'running', progress: 0 }, 202),
      'GET /api/v1/jobs/{id}': () => ({ jobId: 'j1', status: 'succeeded', progress: 100, result: { run: 'r9' } }),
    });
    const journals = await screen.findByRole('group', { name: 'Journals' });
    await user.click(within(journals).getByRole('button', { name: 'Reports' }));
    await user.click(await screen.findByRole('link', { name: 'Alarm statistics' }));

    await user.selectOptions(await screen.findByLabelText('Period *'), 'previousWeek');
    await user.click(within(screen.getByTestId('report-locations')).getByRole('searchbox'));
    await user.click(await screen.findByRole('button', { name: 'Campus / Building B' }));
    await user.click(screen.getByRole('button', { name: 'Preview' }));
    const frame = await screen.findByTitle('Preview of the report');
    // No token at all: no script, no form, no window, an origin of its own.
    expect(frame.getAttribute('sandbox')).toBe('');
    expect(frame.getAttribute('srcdoc')).toContain('Seven alarms');
    const request = { template: template.key, parameters: { range: { relative: 'previousWeek' }, locations: ['b'] } };
    expect(h.server.requests.find((r) => r.url.pathname.endsWith('/preview'))?.body).toEqual(request);

    expect(screen.getByRole<HTMLInputElement>('checkbox', { name: /^PDF.*is not installed/ }).disabled).toBe(true);
    await user.click(screen.getByRole('checkbox', { name: 'Excel (XLSX)' }));
    await user.click(screen.getByRole('button', { name: 'Make the report' }));
    expect(await screen.findByTestId('report-file-html')).toBeTruthy();
    expect(h.server.requests.find((r) => r.method === 'POST' && r.url.pathname.endsWith('/runs'))?.body).toEqual({
      ...request,
      formats: ['html', 'xlsx'],
    });
  });

  it('RPT-U-056 a report that could not be made says why', async () => {
    const user = userEvent.setup();
    await open('/reports/templates/std.alarmStatistics', {
      'POST /api/v1/reports/runs': () => json({ jobId: 'j1', status: 'running', progress: 0 }, 202),
      'GET /api/v1/jobs/{id}': () => ({
        jobId: 'j1',
        status: 'failed',
        progress: 40,
        error: { code: 'reports.render.failed', messageKey: 'reports.render.failed', args: { reason: 'memory' } },
      }),
    });
    await user.selectOptions(await screen.findByLabelText('Period *'), 'previousWeek');
    await user.click(within(screen.getByTestId('report-locations')).getByRole('searchbox'));
    await user.click(await screen.findByRole('button', { name: 'Campus / Building B' }));
    await user.click(screen.getByRole('button', { name: 'Make the report' }));
    expect(await screen.findByText(/^The report is too large for a PDF/)).toBeTruthy();
  });

  it('RPT-U-056 a needed value that is missing is named, and nothing can be made', async () => {
    const user = userEvent.setup();
    await open('/reports/templates/std.alarmStatistics');
    await user.selectOptions(await screen.findByLabelText('Period *'), 'calendar');
    expect(await screen.findByText(/Still needed: .*Period/)).toBeTruthy();
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Make the report' }).disabled).toBe(true);
    await user.selectOptions(screen.getByLabelText('Calendar'), 'night');
    expect(screen.queryByText(/Still needed: .*Period/)).toBeNull();
  });

  it('RPT-U-041 each kind of parameter has its field, and the report is asked for with values of that kind', async () => {
    const user = userEvent.setup();
    const field = (name: string, kind: string, label: string, extra: object = {}) => ({
      name,
      kind,
      label: localized(label),
      ...extra,
    });
    const every = {
      ...template,
      parameters: [
        field('title', 'text', 'Title'),
        field('most', 'number', 'Most rows'),
        field('from', 'priority', 'From priority'),
        field('closed', 'boolean', 'With closed ones'),
        field('groupBy', 'enum', 'Grouped by', { options: ['rule', 'band'] }),
      ],
    };
    const h = await open('/reports/templates/std.alarmStatistics', {
      'GET /api/v1/report-templates/{key}': () => every,
      'POST /api/v1/reports/preview': () => ({ html: '<!DOCTYPE html><p>-</p>' }),
    });
    await user.type(await screen.findByLabelText('Title'), 'Night shift');
    await user.type(screen.getByLabelText('Most rows'), '250');
    const priority = screen.getByLabelText<HTMLInputElement>('From priority');
    expect([priority.type, priority.min, priority.max]).toEqual(['number', '1', '1000']);
    await user.type(priority, '700');
    await user.click(screen.getByRole('checkbox', { name: 'With closed ones' }));
    await user.selectOptions(screen.getByLabelText('Grouped by'), 'band');

    await user.click(screen.getByRole('button', { name: 'Preview' }));
    await screen.findByTitle('Preview of the report');
    expect(h.server.requests.find((r) => r.url.pathname.endsWith('/preview'))?.body).toEqual({
      template: template.key,
      parameters: { title: 'Night shift', most: 250, from: 700, closed: true, groupBy: 'band' },
    });
  });

  it('RPT-U-057 the link of a message opens the report with its files, or says why there are none', async () => {
    const user = userEvent.setup();
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    URL.createObjectURL = vi.fn(() => 'blob:x');
    const h = await open('/reports/runs/r1', { 'GET /api/v1/files/{id}/content': () => new Response('<p>x</p>') });
    await user.click(await screen.findByRole('button', { name: /Download .*Alarm statistics\.html/ }));
    await waitFor(() => expect(click).toHaveBeenCalledOnce());
    expect(h.server.requests.some((r) => r.url.pathname === '/api/v1/files/f1/content')).toBe(true);
    click.mockRestore();
    h.unmount();

    const failed = await open('/reports/runs/r2', {
      'GET /api/v1/reports/runs/{id}': () =>
        run('r2', { status: 'failed', errorCode: 'reports.datasource.forbidden', outputs: [] }),
    });
    expect((await screen.findByRole('alert')).textContent).toBe('No report: the reader may not see all of its data.');
    failed.unmount();

    await open('/reports/runs/r3', { 'GET /api/v1/reports/runs/{id}': () => problem(404, 'reports.run.not_found') });
    expect((await screen.findByRole('alert')).textContent).toBe('There is no such report run.');
  });

  it('RPT-U-080 who manages the schedules chooses an export folder and sees what is wrong with it', async () => {
    const user = userEvent.setup();
    const h = await open('/reports/schedules/new/std.alarmStatistics', {
      ...manager,
      'GET /api/v1/report-schedules/folders': () => ({
        items: [
          { name: 'Archive', problemCode: null },
          { name: 'Share', problemCode: 'reports.export.folder_missing' },
        ],
      }),
      'POST /api/v1/report-schedules': () => json(schedule, 201),
    });
    const folder = await screen.findByLabelText('Write the files into a folder of the server');
    expect(screen.queryByLabelText('Names of the files')).toBeNull();
    await user.selectOptions(folder, 'Share');
    expect(within(screen.getByTestId('report-export')).getByRole('alert').textContent).toMatch(/folder/);
    await user.selectOptions(folder, 'Archive');
    expect(within(screen.getByTestId('report-export')).queryByRole('alert')).toBeNull();
    const pattern = screen.getByLabelText<HTMLInputElement>('Names of the files');
    expect(pattern.value).toBe('{schedule} {date}');
    await user.clear(pattern);
    await user.type(pattern, 'Week {{date}');
    await user.selectOptions(screen.getByLabelText('How often'), 'weekly');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() =>
      expect(
        h.server.requests.find((r) => r.method === 'POST' && r.url.pathname.endsWith('/report-schedules'))?.body,
      ).toMatchObject({ export: { folder: 'Archive', pattern: 'Week {date}' } }),
    );
  });

  it('RPT-U-080 without folders in the settings, or without the right, nothing is said about them', async () => {
    const h = await open('/reports/schedules/new/std.alarmStatistics', manager);
    await screen.findByLabelText('Name');
    await waitFor(() => expect(h.server.requests.some((r) => r.url.pathname.endsWith('/folders'))).toBe(true));
    expect(screen.queryByTestId('report-export')).toBeNull();
    h.unmount();
    const own = await open('/reports/schedules/new/std.alarmStatistics');
    await screen.findByLabelText('Name');
    expect(own.server.requests.some((r) => r.url.pathname.endsWith('/folders'))).toBe(false);
  });

  it('RPT-U-058 who has schedules for oneself chooses no people', async () => {
    const user = userEvent.setup();
    const h = await open('/reports/schedules/new/std.alarmStatistics', {
      'POST /api/v1/report-schedules': () => json(schedule, 201),
    });
    const name = await screen.findByLabelText('Name');
    await user.clear(name);
    await user.type(name, 'Mondays');
    await user.selectOptions(screen.getByLabelText('How often'), 'weekly');
    // Fixed dates would make the same report every time.
    expect(within(screen.getByLabelText('Period *')).queryByRole('option', { name: 'From … to …' })).toBeNull();
    expect(screen.queryByTestId('report-recipients')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() =>
      expect(
        h.server.requests.find((r) => r.method === 'POST' && r.url.pathname.endsWith('/report-schedules'))?.body,
      ).toEqual({
        name: 'Mondays',
        template: template.key,
        parameters: { range: { relative: 'previousDays:30' } },
        trigger: { type: 'cron', expression: '0 6 * * 1' },
        formats: ['html'],
        enabled: true,
        attach: false,
      }),
    );
    expect(await screen.findByText(/Next report:/)).toBeTruthy();
    expect(h.server.requests.some((r) => r.url.pathname.endsWith('/recipients'))).toBe(false);
  });

  it('RPT-U-058 who manages the schedules chooses users and contacts by name', async () => {
    const user = userEvent.setup();
    const h = await open('/reports/schedules/s1', {
      ...manager,
      'GET /api/v1/report-schedules/{id}': () => ({ ...schedule, owner: 'user-2' }),
      'PUT /api/v1/report-schedules/{id}': () => ({ ...schedule, version: 4 }),
    });
    const people = await screen.findByTestId('report-recipients');
    expect(await within(people).findByText('Administrator')).toBeTruthy();
    expect(screen.getByText(/you become its owner/)).toBeTruthy();
    await user.type(within(people).getByRole('searchbox'), 'l');
    // Without an address there is nothing to send to.
    const landlord = await within(people).findByRole<HTMLButtonElement>('button', { name: /Landlord/ });
    expect(landlord.disabled).toBe(true);
    await user.clear(within(people).getByRole('searchbox'));
    await user.click(await within(people).findByRole('button', { name: /Insurer/ }));
    expect(screen.getByText(/External contacts get the files of your report/)).toBeTruthy();
    expect(screen.getByText(/Files in an e-mail stay in the mailbox/)).toBeTruthy();
    await user.click(screen.getByRole('checkbox', { name: 'Send the files by e-mail as well' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Saved.');
    const put = h.server.requests.find((r) => r.method === 'PUT');
    expect(put?.body).toMatchObject({
      recipients: ['user-1'],
      contacts: ['c1'],
      attach: true,
      timeZone: 'Europe/Paris',
    });
  });

  it('RPT-U-058 what somebody else saved is not overwritten', async () => {
    const user = userEvent.setup();
    let saved = schedule;
    await open('/reports/schedules/s1', {
      'GET /api/v1/report-schedules/{id}': () => saved,
      'PUT /api/v1/report-schedules/{id}': () => {
        saved = { ...schedule, name: 'Theirs', version: 4 };
        return problem(409, 'common.version.conflict');
      },
    });
    await user.click(await screen.findByRole('button', { name: 'Save' }));
    await user.click(await screen.findByRole('button', { name: 'Show the saved version' }));
    await waitFor(() => expect(screen.getByLabelText<HTMLInputElement>('Name').value).toBe('Theirs'));
  });

  it('RPT-U-058 a schedule says why there was no report, makes one now and is deleted after a question', async () => {
    const user = userEvent.setup();
    const h = await open('/reports/schedules', {
      'GET /api/v1/report-schedules': () => ({
        items: [
          { ...schedule, enabled: false, problemCode: 'reports.schedule.owner_rights' },
          { ...schedule, id: 's2', trigger: { type: 'calendar', calendar: 'night', edge: 'end' } },
        ],
      }),
      'POST /api/v1/report-schedules/{id}/run-now': () => json({ runs: ['r1'] }, 202),
      'DELETE /api/v1/report-schedules/{id}': () => new Response(null, { status: 204 }),
    });
    const row = (await screen.findAllByTestId('report-schedule'))[0] as HTMLElement;
    expect(within(row).getByRole('alert').textContent).toContain('does not have the rights');
    expect(within(row).getByText(/Every day at .*06:00/)).toBeTruthy();
    expect(within(row).getByText('Switched off')).toBeTruthy();
    expect(
      within(screen.getByTestId('report-schedules')).getByText(/At the end of a period of .*Night shift/),
    ).toBeTruthy();
    expect(screen.queryByRole('checkbox', { name: 'Schedules of everybody' })).toBeNull();
    await user.click(within(row).getByRole('link', { name: 'Every morning' }));
    await user.click(await screen.findByRole('button', { name: 'Make it now' }));
    await user.click(screen.getByRole('button', { name: 'Delete' }));
    expect(h.server.requests.some((r) => r.method === 'DELETE')).toBe(false);
    await user.click(screen.getByTestId('dialog-confirm'));
    expect(await screen.findByTestId('report-schedules')).toBeTruthy();
    expect(
      h.server.requests.filter((r) => r.method !== 'GET' && !r.url.pathname.includes('/auth/')).map((r) => r.method),
    ).toEqual(['POST', 'DELETE']);
  });

  it('RPT-U-059 a trigger and a range are read and written without loss', () => {
    for (const expression of ['0 6 * * *', '30 7 * * 1,5', '5 0 28 * *', '0 6 1 1 *', '0 */4 * * *', '0 6 1 * 1']) {
      expect(writeTrigger(readTrigger({ type: 'cron', expression }))).toEqual({ type: 'cron', expression });
    }
    const shift = { type: 'calendar', calendar: 'night', edge: 'end' } as const;
    expect(writeTrigger(readTrigger(shift))).toEqual(shift);
    expect(readTrigger({ type: 'cron', expression: '0 6 1 * 1' }).kind).toBe('cron');
    expect(writeTrigger({ ...readTrigger(undefined), kind: 'weekly', days: [] })).toBeUndefined();
    for (const value of [
      { relative: 'today' },
      { relative: 'previousDays:30' },
      { relative: 'previousCalendarPeriod:night' },
      { from: '2026-12-01T00:00:00Z', to: '2026-12-02T00:00:00Z' },
    ]) {
      expect(writeRange(readRange(value))).toEqual(value);
    }
    expect(writeRange({ ...readRange({ relative: 'previousDays:3' }), count: Number.NaN })).toBeUndefined();
  });
});
