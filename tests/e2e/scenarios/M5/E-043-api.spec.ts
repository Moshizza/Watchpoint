/**
 * E-043 — Retention purge and what the reports still know (Architecture/tests/e2e-scenarios.md §6). Old rows are put into the
 * database; the setting is published as any other configuration, there is no page for it yet.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  reportFailure,
  sql,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

const day = 24 * 60 * 60 * 1000;
/** The one object of the type `history.settings`. */
const settings = { type: 'history.settings', id: 'b157b157-5e77-4000-8000-000000000001' };

let node: RunningNode;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
});

test.afterEach(async () => {
  await reportFailure(undefined, node);
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const count = async (table: string, days: number) =>
  Number(
    await sql(node.database, `select count(*) from wp_history.${table} where time < now() - interval '${days} days'`),
  );

/** What the journal holds from `days` ago until yesterday. */
const journal = async (api: ApiDriver, kind: string, days: number) => {
  const query = new URLSearchParams({
    from: new Date(Date.now() - days * day).toISOString(),
    to: new Date(Date.now() - day).toISOString(),
    kind,
    limit: '100',
  });
  return (await api.get<{ items: unknown[] }>(`/api/v1/events?${query}`)).items.length;
};

/** One number of a source over the last 30 days. */
const figure = async (api: ApiDriver, source: string, column: string) => {
  const name = (text: string) => ({ default: text, translations: {} });
  const { html } = await api.post<{ html: string }>('/api/v1/report-template-documents/preview', {
    document: {
      key: 'site.count',
      name: name('Count'),
      page: {},
      parameters: [],
      blocks: [
        {
          type: 'kpi',
          id: 'k',
          items: [
            {
              label: name('Number'),
              data: {
                source,
                arguments: {
                  range: { relative: 'previousDays:30' },
                  ...(source === 'events.counts' ? { groupBy: 'kind' } : {}),
                },
              },
              column,
              aggregate: 'max',
            },
          ],
        },
      ],
    },
    parameters: {},
  });
  return /<div class="value">([^<]*)</.exec(html)?.[1];
};

test('E-043 what a shorter retention takes away, and what stays', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const rule = (await admin.get<{ id: string; key: string }[]>('/api/v1/alarm-rules'))[0]!;
  // 40 events of 3, 10 and 20 days ago, and an alarm of each of these days.
  await sql(
    node.database,
    `insert into wp_history.events (time, id, seq, kind, category, severity, origin_type, payload, title_key, title_args)
       select now() - d * interval '1 day', gen_random_uuid(), 0, 'test.retention', 0, 1, 0, '{}', 'events.x.title', '{}'
       from unnest(array[3, 10, 20]) d, generate_series(1, 40);
     insert into wp_history.alarms (time, id, rule_id, rule_key, rule_version, source_name, state, priority_initial, priority_final, count, last_occurrence_at, escalation_level)
       select now() - d * interval '1 day', gen_random_uuid(), '${rule.id}', '${rule.key}', 1, 'Old door', 6, 200, 200, 1, now(), 0
       from unnest(array[3, 10, 20]) d;`,
  );
  expect(await journal(admin, 'test.retention', 30)).toBe(100);
  expect(await figure(admin, 'events.counts', 'count')).toBe('120');
  expect(await figure(admin, 'alarms.stats', 'raised')).toBe('3');
  const audited = (await audit(admin)).length;
  expect(audited).toBeGreaterThan(0);

  // Step 1: seven days, the least that is allowed; the draft warns that history is lost for good.
  const warnings = await admin.publish('Short history', [
    {
      ref: settings,
      operation: 'update',
      content: {
        retentionDays: {
          events: 7,
          alarms: 1095,
          commands: 365,
          propertyChanges: 90,
          aggregates: 1095,
          personalFields: 7,
        },
      },
    },
  ]);
  expect(warnings).toContainEqual(
    expect.objectContaining({
      code: 'history.retention.shortened',
      args: expect.objectContaining({ newDays: 7 }) as unknown,
    }),
  );

  // Step 2: the older events go, from the journal and from the reports; younger ones and all alarms stay.
  await expect.poll(() => count('events', 8), { timeout: 90_000 }).toBe(0);
  expect(await journal(admin, 'test.retention', 30)).toBe(40);
  expect(await figure(admin, 'events.counts', 'count')).toBe('40');
  expect(await count('alarms', 8)).toBe(2);
  expect(await figure(admin, 'alarms.stats', 'raised')).toBe('3');

  // Step 3: the audit trail has its own retention, and says who shortened the history.
  await expect.poll(async () => (await audit(admin)).length).toBeGreaterThan(audited);
  expect((await audit(admin)).some((a) => a.includes('publish'))).toBe(true);
});

async function audit(api: ApiDriver): Promise<string[]> {
  const query = new URLSearchParams({
    from: new Date(Date.now() - day).toISOString(),
    to: new Date(Date.now() + 60_000).toISOString(),
    limit: '200',
  });
  return (await api.get<{ items: { action: string }[] }>(`/api/v1/audit?${query}`)).items.map((a) => a.action);
}
