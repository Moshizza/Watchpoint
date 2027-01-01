/**
 * E-044 — Privacy: subject search, export, pseudonymisation (Architecture/tests/e2e-scenarios.md §6). The requests go through
 * the API, there is no page yet; the journal page shows what a person with and without the right sees.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  launchDesktop,
  operatorLogin,
  operatorPassword,
  reportFailure,
  sql,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

const person = { ref: 'Holder 0042', name: 'Camille Durand' };
const other = { ref: 'Holder 0043', name: 'Nadia Farsi' };
const passage = (at: number, door: number, who: typeof person) => ({
  at: `PT${at}S`,
  device: `door-000${door}-r1`,
  event: 'accessEvents.granted',
  payload: { holderRef: who.ref, holderName: who.name, credentialRef: `card of ${who.ref}`, direction: 'in' },
});
/** Three passages of the person and one of somebody else. */
const scenario = {
  loop: false,
  steps: [passage(2, 1, person), passage(3, 2, person), passage(4, 3, person), passage(5, 4, other)],
};

interface Job {
  status: string;
  result?: Record<string, unknown> | null;
  error?: unknown;
}

interface Passage {
  id: string;
  payload: Record<string, unknown>;
  masked: boolean;
}

interface AuditEntry {
  action: string;
  reason: string | null;
}

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const day = 24 * 60 * 60 * 1000;
const window = () =>
  new URLSearchParams({
    from: new Date(Date.now() - 30 * day).toISOString(),
    to: new Date(Date.now() + 60_000).toISOString(),
    limit: '100',
  });

const passages = async (api: ApiDriver) => {
  const query = window();
  query.set('kind', 'accessEvents.granted');
  return (await api.get<{ items: Passage[] }>(`/api/v1/events?${query}`)).items;
};

/** A value of a payload, out of its typed form. */
const text = (value: unknown) =>
  value !== null && typeof value === 'object' && 'v' in value ? String((value as { v: unknown }).v) : value;

/** Starts a job and waits for its result. */
async function job(
  api: ApiDriver,
  path: string,
  body: unknown,
): Promise<{ id: string; result: Record<string, unknown> }> {
  const { jobId } = await api.post<{ jobId: string }>(path, body);
  let state: Job = { status: 'running' };
  await expect
    .poll(async () => (state = await api.get<Job>(`/api/v1/jobs/${jobId}`)).status, { timeout: 60_000 })
    .not.toBe('running');
  expect(state, JSON.stringify(state)).toMatchObject({ status: 'succeeded' });
  return { id: jobId, result: state.result ?? {} };
}

/** The journal page, with the passages in it. */
async function journalRows(page: Page) {
  await page.getByRole('group', { name: 'Journals' }).getByRole('button', { name: 'Events' }).click();
  const journal = page.getByTestId('event-journal');
  await journal.getByRole('radio', { name: 'History' }).click();
  await journal.getByTestId('event-filter-kind').fill('accessEvents.granted');
  await journal.getByTestId('event-apply').click();
  const rows = journal.getByTestId('event-row');
  await expect(rows.first()).toBeVisible({ timeout: 15_000 });
  return rows;
}

test('E-044 a person is found, exported and erased', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  await admin.device('door-0001-r1');
  await admin.setSimulatorSettings('Simulator', { failures: [], scenario: JSON.stringify(scenario) });
  await expect.poll(async () => (await passages(admin)).length, { timeout: 30_000 }).toBe(4);
  // The same passages again 20 days ago: the node has been here for minutes only.
  await sql(
    node.database,
    `insert into wp_history.events select (jsonb_populate_record(e, jsonb_build_object(
       'id', gen_random_uuid(), 'time', e.time - interval '20 days', 'source_time', e.source_time - interval '20 days'))).*
     from wp_history.events e where kind = 'accessEvents.granted'`,
  );

  // Step 1: the search finds the passages of the 30 days, and names nobody.
  const search = await job(admin, '/api/v1/privacy/search', { personRef: person.ref });
  expect(search.result).toMatchObject({ rows: { events: 6 }, relatedReferences: [`card of ${person.ref}`] });
  expect(JSON.stringify(search.result)).not.toContain(person.name);
  const { first, last } = search.result as { first?: string; last?: string };
  expect(Date.parse(last ?? '') - Date.parse(first ?? '')).toBeGreaterThan(19 * day);

  // Step 2: the export holds the person and nobody else, for the one who asked.
  const exported = await job(admin, '/api/v1/privacy/export', { personRef: person.ref });
  const file = await (await admin.raw('GET', `/api/v1/privacy/export/${exported.id}/file`)).text();
  expect((JSON.parse(file) as { events: unknown[] }).events).toHaveLength(6);
  expect(file).toContain(person.name);
  expect(file).not.toContain(other.name);

  // Step 3: without the right to personal data no name is shown, with it all are.
  const operator = await ApiDriver.signIn(operatorLogin, operatorPassword);
  const masked = await passages(operator);
  expect(masked).toHaveLength(8);
  expect(masked.every((e) => e.masked)).toBe(true);
  expect(JSON.stringify(masked)).not.toMatch(/Camille|Nadia/);
  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  await expect(page.getByRole('tree')).toBeVisible({ timeout: 30_000 });
  const rows = await journalRows(page);
  // Around a value there are marks for the writing direction.
  const named = new RegExp(`Access granted to \\W*Cardholder #\\W*${person.ref}`);
  await expect(rows.filter({ hasText: named }).first()).toBeVisible();
  await expect(page.getByTestId('event-journal')).not.toContainText(/Camille|Nadia/);

  // Step 4: erased with a reason and a proof; the passages stay, under one pseudonym a month.
  const proof = await admin.post<{ stepUpToken: string }>('/api/v1/auth/step-up', { password: adminPassword });
  await job(admin, '/api/v1/privacy/erase', { personRef: person.ref, reason: 'Request 12', ...proof });
  const after = await passages(admin);
  expect(after).toHaveLength(8);
  expect(JSON.stringify(after)).not.toContain(person.name);
  expect(JSON.stringify(after)).not.toContain(person.ref);
  const refs = after.map((e) => String(text(e.payload['holderRef'])));
  const erased = refs.filter((ref) => ref !== other.ref);
  expect(erased).toHaveLength(6);
  expect(refs.filter((ref) => ref === other.ref)).toHaveLength(2);
  expect(new Set(erased).size).toBeLessThanOrEqual(2);
  expect((await job(admin, '/api/v1/privacy/search', { personRef: person.ref })).result).toMatchObject({
    rows: { events: 0 },
  });

  // On record, and the audit trail is still whole.
  let entries: AuditEntry[] = [];
  await expect
    .poll(
      async () => {
        entries = (await admin.get<{ items: AuditEntry[] }>(`/api/v1/audit?${window()}`)).items;
        return entries.some((e) => e.action === 'privacy.subjectErased');
      },
      { timeout: 15_000 },
    )
    .toBe(true);
  expect(entries.map((e) => e.action)).toEqual(
    expect.arrayContaining(['privacy.subjectSearched', 'privacy.subjectExported', 'privacy.subjectEraseRequested']),
  );
  expect(entries.find((e) => e.action === 'privacy.subjectErased')?.reason).toBe('Request 12');
  expect(JSON.stringify(entries)).not.toContain(person.name);
  const verified = await job(admin, '/api/v1/audit/verification', undefined);
  const chains = verified.result as unknown as { valid: boolean; recordsChecked: number }[];
  expect(chains.length).toBeGreaterThan(0);
  expect(chains.every((chain) => chain.valid && chain.recordsChecked > 0)).toBe(true);
});
