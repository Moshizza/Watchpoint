import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { problem, type Handler } from '@watchpoint/operation/testing';
import { draftOf } from './test-support/fixtures.tsx';
import { renderRegistry } from './test-support/registry.tsx';
import {
  bindSource,
  copyTemplate,
  newTemplate,
  type DataSource,
  type TemplateDocument,
  type TemplateParameter,
} from './reports/reportTypes.ts';

const n = (text: string) => ({ default: text, translations: {} });

const sources: DataSource[] = [
  {
    key: 'alarms.stats',
    labelKey: 'reports.sources.alarms.stats.label',
    arguments: [
      { name: 'range', kind: 'timeRange', required: true },
      { name: 'locations', kind: 'scope' },
      { name: 'groupBy', kind: 'enum', options: ['rule', 'band'] },
    ],
    columns: [
      { name: 'rule', labelKey: 'reports.columns.rule', type: 'text', numeric: false },
      { name: 'raised', labelKey: 'reports.columns.raised', type: 'wholeNumber', numeric: true },
      { name: 'closed', labelKey: 'reports.columns.closed', type: 'wholeNumber', numeric: true },
    ],
    sensitive: false,
  },
  {
    key: 'audit.list',
    labelKey: 'reports.sources.audit.list.label',
    arguments: [{ name: 'range', kind: 'timeRange', required: true }],
    columns: [{ name: 'action', labelKey: 'reports.columns.action', type: 'text', numeric: false }],
    sensitive: true,
  },
  {
    key: 'property.series',
    labelKey: 'reports.sources.property.series.label',
    arguments: [
      { name: 'range', kind: 'timeRange', required: true },
      { name: 'devices', kind: 'devices', required: true },
      { name: 'property', kind: 'property', required: true },
      { name: 'period', kind: 'enum', required: true, options: ['hour', 'day'] },
    ],
    columns: [
      { name: 'period', labelKey: 'reports.columns.period', type: 'date', numeric: false },
      { name: 'mean', labelKey: 'reports.columns.mean', type: 'number', numeric: true },
    ],
    sensitive: false,
  },
  {
    key: 'commands.list',
    labelKey: 'reports.sources.commands.list.label',
    arguments: [
      { name: 'range', kind: 'timeRange', required: true },
      { name: 'users', kind: 'users' },
      { name: 'userGroups', kind: 'userGroups' },
    ],
    columns: [{ name: 'command', labelKey: 'reports.columns.command', type: 'text', numeric: false }],
    sensitive: false,
  },
];

const coldRoom = {
  id: 'd1',
  type: { id: 'env.sensor', version: '1.0.0' },
  displayName: 'Cold room',
  name: null,
  vendorName: 'S1',
};
const property = (valueType: string, mode = 'everyChange') => ({ valueType, history: { mode } });
const devices: Record<string, Handler> = {
  'GET /api/v1/devices': () => ({ items: [coldRoom], nextCursor: null }),
  'GET /api/v1/types/{id}/versions/{version}': () => ({
    ref: coldRoom.type,
    category: 'generic',
    lineage: [],
    capabilities: {},
    properties: {
      'climate.temperature': property('decimal'),
      'climate.state': property('enum'),
      'climate.raw': property('integer', 'none'),
    },
    events: {},
  }),
};

const week: TemplateDocument = {
  key: 'site.week',
  name: n('The week'),
  parameters: [
    { name: 'range', kind: 'timeRange', label: n('Period'), default: { relative: 'previousWeek' }, required: true },
  ],
  blocks: [
    { type: 'title', id: 'title1', text: n('Hello'), level: 1 },
    {
      type: 'table',
      id: 'table1',
      data: { source: 'alarms.stats', arguments: { range: '{{param.range}}' } },
      columns: [{ name: 'rule' }, { name: 'raised' }],
    },
  ],
  page: { size: 'a4', orientation: 'portrait' },
};

const base: Record<string, Handler> = {
  'GET /api/v1/report-data-sources': () => ({ items: sources }),
  'GET /api/v1/report-template-documents': () => ({
    items: [
      { id: 'w1', key: 'site.week', name: n('The week'), standard: false, version: 2 },
      { id: null, key: 'std.alarmStatistics', name: n('Alarm statistics'), standard: true, version: 0 },
    ],
  }),
  'GET /api/v1/report-template-documents/{id}': ({ params }) =>
    params['id'] === 'std.alarmStatistics'
      ? { id: null, standard: true, version: 0, document: { ...week, key: 'std.alarmStatistics' } }
      : { id: 'w1', standard: false, version: 2, document: week },
  'POST /api/v1/report-template-documents/preview': () => ({ html: '<!DOCTYPE html><p>Seven alarms</p>' }),
  'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': () => ({
    source: 'live',
    document: { ref: { type: 'reports.template', id: 'w1' }, content: week, version: 2 },
    liveVersion: 2,
  }),
};

const open = (path: string, options: { routes?: Record<string, Handler>; permissions?: string[] } = {}) =>
  renderRegistry({
    initialEntries: [path],
    draft: draftOf(),
    permissions: options.permissions ?? ['config.reports.view', 'config.reports.edit', 'reports.run'],
    routes: { ...base, ...options.routes },
  });

describe('report templates', () => {
  it('RPT-U-061 a standard template is changed as a copy under a key of the site', async () => {
    const user = userEvent.setup();
    const h = await open('/config/report-templates');
    const row = await screen.findByTestId('template-std.alarmStatistics');
    // Only a copy: there is no link to change it.
    expect(within(row).queryByRole('link')).toBeNull();
    expect(within(screen.getByTestId('template-site.week')).getByRole('link', { name: 'The week' })).toBeTruthy();
    await user.click(within(row).getByRole('button', { name: /Copy/ }));
    await waitFor(() => expect(screen.getByLabelText<HTMLInputElement>('Key').value).toBe('site.alarmStatistics'));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    expect(h.stored[0]).toMatchObject({
      ref: { type: 'reports.template' },
      operation: 'create',
      content: { key: 'site.alarmStatistics', name: { default: 'The week' }, blocks: week.blocks },
    });
  });

  it('RPT-U-072 the name of a copy holds nothing but what is read', async () => {
    const user = userEvent.setup();
    const h = await open('/config/report-templates');
    await user.click(within(await screen.findByTestId('template-site.week')).getByRole('button', { name: /Copy/ }));
    await screen.findByDisplayValue(/The week.* \(copy\)/);
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    expect(h.stored[0]).toMatchObject({ content: { name: { default: 'The week (copy)' } } });
  });

  it('RPT-U-062 blocks are added with their data, moved and stored', async () => {
    const user = userEvent.setup();
    const h = await open('/config/report-templates/w1');
    // The form is open once the document is there.
    await screen.findByTestId('report-blocks-title1');
    await user.selectOptions(screen.getByLabelText('Add'), 'chart');
    const chart = await screen.findByTestId('report-blocks-chart1');
    await user.selectOptions(within(chart).getByLabelText('Data'), 'alarms.stats');
    // The period is taken from the question of that name.
    expect(within(chart).getByLabelText<HTMLSelectElement>('Period *').value).toBe('range');
    await user.selectOptions(within(chart).getByLabelText('Rows by'), 'Always the same');
    await user.selectOptions(within(chart).getByLabelText(/Rows by.*value/), 'rule');
    await user.selectOptions(within(chart).getByLabelText('Along the axis'), 'rule');
    // Only columns with numbers can be values.
    const values = within(chart).getByRole('group', { name: 'Values' });
    expect(within(values).getAllByRole('checkbox')).toHaveLength(2);
    await user.click(within(values).getByRole('checkbox', { name: 'Alarms' }));
    act(() =>
      within(chart)
        .getByRole('button', { name: /^Move .*Alt with/ })
        .focus(),
    );
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    expect((h.stored[0] as unknown as { content: TemplateDocument }).content.blocks).toEqual([
      week.blocks[0],
      {
        type: 'chart',
        id: 'chart1',
        kind: 'bar',
        x: 'rule',
        series: ['raised'],
        splitBy: null,
        data: { source: 'alarms.stats', arguments: { range: '{{param.range}}', groupBy: 'rule' } },
      },
      week.blocks[1],
    ]);
  });

  it('RPT-U-062 the columns of a table are chosen, ordered and belong to its data', async () => {
    const user = userEvent.setup();
    const h = await open('/config/report-templates/w1');
    const table = await screen.findByTestId('report-blocks-table1');
    const columns = within(table).getByTestId('report-columns');
    await user.click(within(columns).getByRole('button', { name: /Move .*Alarms.* up$/ }));
    await user.selectOptions(within(table).getByLabelText('Add a column'), 'closed');
    const names = () =>
      within(within(table).getByTestId('report-columns'))
        .getAllByRole('listitem')
        .map((item) => item.dataset['testid']);
    expect(names()).toEqual(['report-columns-raised', 'report-columns-rule', 'report-columns-closed']);
    await user.selectOptions(within(table).getByLabelText('Data'), 'audit.list');
    expect(within(table).queryByTestId('report-columns')).toBeNull();
    expect(within(table).getByText(/This data is sensitive/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    expect((h.stored[0] as unknown as { content: TemplateDocument }).content.blocks[1]).toMatchObject({
      columns: null,
      data: { source: 'audit.list', arguments: { range: '{{param.range}}' } },
    });
  });

  it('RPT-U-063 the preview follows what is in the form, in the frame that runs nothing', async () => {
    const user = userEvent.setup();
    let refuse = false;
    const h = await open('/config/report-templates/w1', {
      routes: {
        'POST /api/v1/report-template-documents/preview': ({ body }) =>
          refuse
            ? problem(422, 'reports.template.invalid', {
                args: { path: '/blocks/0/text', reason: 'missing', name: '' },
              })
            : { html: `<p>${(body as { document: TemplateDocument }).document.name.default}</p>` },
      },
    });
    const frame = await screen.findByTitle('Preview of the report', undefined, { timeout: 4000 });
    expect(frame.getAttribute('sandbox')).toBe('');
    expect(frame.getAttribute('srcdoc')).toBe('<p>The week</p>');
    const asked = () => h.server.requests.filter((r) => r.url.pathname.endsWith('/preview'));
    expect(asked()).toHaveLength(1);
    expect(asked()[0]?.body).toEqual({ document: week, parameters: { range: { relative: 'previousWeek' } } });

    const name = screen.getAllByTestId('localized-default-input')[0] as HTMLInputElement;
    await user.type(name, '!!!');
    await waitFor(
      () => expect(screen.getByTitle('Preview of the report').getAttribute('srcdoc')).toBe('<p>The week!!!</p>'),
      {
        timeout: 4000,
      },
    );
    // Once for what was typed, not for each letter.
    expect(asked()).toHaveLength(2);

    // While it is not complete, the last one stays and the reason is said.
    refuse = true;
    await user.type(name, '?');
    expect((await screen.findByTestId('preview-problem', undefined, { timeout: 4000 })).textContent).toBe(
      'A value is missing here.',
    );
    expect(screen.getByTitle('Preview of the report').getAttribute('srcdoc')).toBe('<p>The week!!!</p>');
  });

  it('RPT-U-063 without the right to make reports there is no preview, and without the right to edit nothing changes', async () => {
    const h = await open('/config/report-templates/w1', { permissions: ['config.reports.view'] });
    expect(await screen.findByText('You need the right to make reports to see a preview.')).toBeTruthy();
    expect(screen.getByLabelText<HTMLInputElement>('Key').closest('fieldset')?.disabled).toBe(true);
    expect(h.server.requests.some((r) => r.url.pathname.endsWith('/preview'))).toBe(false);
  });

  it('RPT-U-064 the problems of the server stand where they are', async () => {
    const user = userEvent.setup();
    const at = (path: string, reason: string, name = '') => ({
      severity: 'error' as const,
      code: 'reports.template.invalid',
      args: { path, reason, name },
      object: { type: 'reports.template', id: 'w1' },
      path,
      fixes: [],
    });
    await open('/config/report-templates/w1', {
      routes: {
        'PUT /api/v1/drafts/{id}/entries': () => ({
          draft: draftOf(),
          entry: {},
          problems: [
            at('/blocks/0/text', 'parameter_unknown', 'nobody'),
            at('/blocks/1/data/arguments/range', 'missing'),
            at('/key', 'duplicate'),
          ],
        }),
      },
    });
    await user.type(await screen.findByLabelText('Key'), 'x');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    const title = await screen.findByTestId('report-blocks-title1');
    expect(await within(title).findByText(/There is no question with the name .*nobody/)).toBeTruthy();
    const data = within(screen.getByTestId('report-blocks-table1')).getByTestId('report-data');
    expect(within(data).getByText('A value is missing here.')).toBeTruthy();
    expect(screen.getAllByText('A value is missing here.')).toHaveLength(1);
    expect(screen.getByText('This name is used twice.')).toBeTruthy();
  });

  it('RPT-U-069 the values of a property are chosen by device, and only properties with numbers are offered', async () => {
    const user = userEvent.setup();
    const h = await open('/config/report-templates/w1', { routes: devices });
    await screen.findByTestId('report-blocks-title1');
    await user.selectOptions(screen.getByLabelText('Add'), 'chart');
    const chart = await screen.findByTestId('report-blocks-chart1');
    await user.selectOptions(within(chart).getByLabelText('Data'), 'property.series');
    const offered = () =>
      within(within(chart).getByLabelText('Property *'))
        .getAllByRole('option')
        .map((o) => (o as HTMLOptionElement).value)
        .filter((v) => v !== '');
    expect(offered()).toEqual([]);
    await user.selectOptions(within(chart).getByLabelText('Devices *'), 'Always the same');
    await user.click(within(within(chart).getByTestId('report-devices')).getByRole('searchbox'));
    await user.click(await within(chart).findByRole('button', { name: 'Cold room' }));
    await waitFor(() => expect(offered()).toEqual(['climate.temperature']));
    await user.selectOptions(within(chart).getByLabelText('Property *'), 'climate.temperature');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    const { blocks } = (h.stored[0] as unknown as { content: TemplateDocument }).content;
    expect(blocks.at(-1)).toMatchObject({
      data: {
        source: 'property.series',
        arguments: { range: '{{param.range}}', devices: ['d1'], property: 'climate.temperature' },
      },
    });
  });

  it('RPT-U-069 when the devices are asked, those of the preview say which properties there are', async () => {
    const asked: TemplateDocument = {
      ...week,
      parameters: [...week.parameters, { name: 'devices', kind: 'devices', label: n('Which'), required: true }],
      blocks: [
        {
          type: 'table',
          id: 'table1',
          data: { source: 'property.series', arguments: { devices: '{{param.devices}}' } },
        },
      ],
    };
    const user = userEvent.setup();
    await open('/config/report-templates/w1', {
      routes: {
        ...devices,
        'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': () => ({
          source: 'live',
          document: { ref: { type: 'reports.template', id: 'w1' }, content: asked, version: 2 },
          liveVersion: 2,
        }),
      },
    });
    const preview = await screen.findByTestId('template-preview');
    await user.click(await within(preview).findByRole('searchbox', { name: /Which/ }));
    await user.click(await within(preview).findByRole('button', { name: 'Cold room' }));
    const table = screen.getByTestId('report-blocks-table1');
    await waitFor(() =>
      expect(
        within(within(table).getByLabelText('Property *')).getByRole('option', { name: 'climate.temperature' }),
      ).toBeTruthy(),
    );
  });

  it('RPT-U-070 persons are chosen by name with the right for it, and the editor says what that means', async () => {
    const user = userEvent.setup();
    const routes: Record<string, Handler> = {
      'GET /api/v1/report-people': () => ({ items: [{ id: 'u1', name: 'Ana Lopez' }], nextCursor: null }),
      'GET /api/v1/report-people/groups': () => ({ items: [{ id: 'g1', name: 'Night shift' }], nextCursor: null }),
    };
    const add = async () => {
      await screen.findByTestId('report-blocks-title1');
      await user.selectOptions(screen.getByLabelText('Add'), 'table');
      const table = await screen.findByTestId('report-blocks-table2');
      await user.selectOptions(within(table).getByLabelText('Data'), 'commands.list');
      expect(within(table).queryByText(/report about their work/)).toBeNull();
      await user.selectOptions(within(table).getByLabelText('User groups'), 'Always the same');
      return table;
    };
    const h = await open('/config/report-templates/w1', {
      routes,
      permissions: ['config.reports.view', 'config.reports.edit', 'reports.run', 'reports.operators'],
    });
    const table = await add();
    await user.click(within(within(table).getByTestId('report-userGroups')).getByRole('searchbox'));
    await user.click(await within(table).findByRole('button', { name: 'Night shift' }));
    expect(within(table).getByText(/report about their work/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(h.stored).toHaveLength(1));
    const { blocks } = (h.stored[0] as unknown as { content: TemplateDocument }).content;
    expect(blocks.at(-1)).toMatchObject({ data: { arguments: { userGroups: ['g1'] } } });
  });

  it('RPT-U-070 without the right nobody is offered', async () => {
    const user = userEvent.setup();
    await open('/config/report-templates/w1');
    await screen.findByTestId('report-blocks-title1');
    await user.selectOptions(screen.getByLabelText('Add'), 'table');
    const table = await screen.findByTestId('report-blocks-table2');
    await user.selectOptions(within(table).getByLabelText('Data'), 'commands.list');
    await user.selectOptions(within(table).getByLabelText('Users'), 'Always the same');
    expect(within(table).getByText(/You need the right for reports about the work of persons/)).toBeTruthy();
    expect(within(table).queryByRole('searchbox')).toBeNull();
  });

  it('RPT-U-065 a source takes its arguments from the questions, and keeps what still fits', () => {
    const [stats, audit] = sources as [DataSource, DataSource];
    const asked: TemplateParameter[] = [
      { name: 'when', kind: 'timeRange', label: n('When') },
      { name: 'locations', kind: 'text', label: n('Not of this kind') },
    ];
    const bound = bindSource(stats, asked);
    expect(bound).toEqual({ source: 'alarms.stats', arguments: { range: '{{param.when}}' } });
    const own = { source: 'alarms.stats', arguments: { range: { relative: 'today' }, groupBy: 'rule' } };
    expect(bindSource(audit, asked, own, stats).arguments).toEqual({ range: { relative: 'today' } });
    expect(newTemplate('Period').parameters[0]?.name).toBe('range');
    const copy = (key: string, keys: string[]) => copyTemplate({ ...week, key }, (name) => `${name} (copy)`, keys);
    expect(copy('std.shiftReport', []).key).toBe('site.shiftReport');
    expect(copy('site.week', ['site.week'])).toMatchObject({ key: 'site.week1', name: { default: 'The week (copy)' } });
  });
});
