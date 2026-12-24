/**
 * E-016 — Event journal (Architecture/tests/e2e-scenarios.md §3).
 * Seed m2-site; "busy activity" is a generated timeline (C-SIM §6.5), so the counts are deterministic whatever the
 * site's local hour (random rates drop outside business hours): for 2 minutes, every second one access granted and two
 * access denied on the 20 door readers, each naming a holder (personal data, MOD `personalData`). The operator has no
 * `operate.personalData.view`: holder names are masked for them (EVT §6).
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
  startNode,
  type Desktop,
  type RunningNode,
  reportFailure,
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
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const seconds = 120;
const holder = 'Camille Durand';
const reader = (n: number) => `door-${String((n % 20) + 1).padStart(4, '0')}-r1`;
const busy = {
  steps: Array.from({ length: seconds }, (_, s) => [
    {
      at: `PT${s + 1}S`,
      device: reader(s),
      event: 'accessEvents.granted',
      payload: { holderRef: 'H-1', holderName: holder, credentialRef: 'C-1', direction: 'in' },
    },
    ...[0, 1].map((k) => ({
      at: `PT${s + 1}S`,
      device: reader(s + 7 + k),
      event: 'accessEvents.denied',
      payload: { holderRef: 'H-2', holderName: holder, credentialRef: 'C-2', reason: 'noRights' },
    })),
  ]).flat(),
};
const deniedTotal = seconds * 2;

interface JournalPage {
  items: {
    id: string;
    kind: string;
    sourceTime: string | null;
    receivedTime: string;
    source: { displayName: string } | null;
    payload: Record<string, unknown>;
    masked: boolean;
  }[];
  nextCursor: string | null;
}

/** Every event of a journal query (EVT §8), following the cursor. */
async function journal(api: ApiDriver, query: Record<string, string>): Promise<JournalPage['items']> {
  const items: JournalPage['items'] = [];
  let cursor: string | null = null;
  do {
    const params = new URLSearchParams({ ...query, limit: '500', ...(cursor ? { cursor } : {}) });
    const page: JournalPage = await api.get(`/api/v1/events?${params}`);
    items.push(...page.items);
    cursor = page.nextCursor;
  } while (cursor);
  return items;
}

/** A payload value, unwrapped from the typed form (`{ k, v }`) the journal uses. */
const text = (value: unknown) =>
  value !== null && typeof value === 'object' && 'v' in value ? String((value as { v: unknown }).v) : value;

/** The `datetime-local` value of a time in UTC (DateTimeInput's default zone). */
const utcInput = (time: Date) => time.toISOString().slice(0, 16);

/** Captures the file the journal's export would save (an object URL clicked through an anchor, events/hooks.ts). */
async function captureDownloads(page: Page): Promise<() => Promise<{ name: string; text: string }[]>> {
  await page.evaluate(() => {
    const files: Promise<{ name: string; text: string }>[] = [];
    (window as unknown as { __wpDownloads: typeof files }).__wpDownloads = files;
    // The page's CSP may refuse fetching blob: URLs, so the Blob is kept when its URL is made.
    const blobs = new Map<string, Blob>();
    const createObjectURL = URL.createObjectURL.bind(URL);
    URL.createObjectURL = (object: Blob | MediaSource) => {
      const url = createObjectURL(object);
      if (object instanceof Blob) {
        blobs.set(url, object);
      }
      return url;
    };
    HTMLAnchorElement.prototype.click = function (this: HTMLAnchorElement) {
      const blob = blobs.get(this.href);
      if (this.download && blob !== undefined) {
        const name = this.download;
        files.push(blob.text().then((text) => ({ name, text })));
      }
    };
  });
  return () =>
    page.evaluate(() =>
      Promise.all((window as unknown as { __wpDownloads: Promise<{ name: string; text: string }>[] }).__wpDownloads),
    );
}

test('E-016 event journal', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  await grantOperator(admin);
  const operator = await ApiDriver.signIn(operatorLogin, operatorPassword);

  const { page } = desktop;
  await desktop.addSite(node.url);
  await desktop.signIn(operatorLogin, operatorPassword);
  await expect(page.getByRole('tree')).toBeVisible({ timeout: 30_000 });
  // The shell has no menu entry for the journals yet: opened as a notification would.
  await desktop.navigate('/events');
  const journalView = page.getByTestId('event-journal');
  await expect(journalView).toBeVisible();

  const zero = await admin.setSimulatorSettings('Simulator', { failures: [], scenario: JSON.stringify(busy) });

  // Step 1: live journal, newest first; pause buffers and counts.
  const rows = journalView.getByTestId('event-row');
  await expect.poll(() => rows.count(), { timeout: 15_000 }).toBeGreaterThanOrEqual(10);
  const times = await rows
    .locator('[data-testid="event-time"]')
    .evaluateAll((nodes) => nodes.map((node) => Date.parse(node.getAttribute('datetime') ?? '')));
  expect(
    [...times].sort((a, b) => b - a),
    'newest first',
  ).toEqual(times);
  await journalView.getByTestId('event-pause').click();
  await expect(journalView.getByTestId('event-pause')).toHaveAttribute('aria-pressed', 'true');
  const shown = await rows.first().getAttribute('data-event');
  const newCount = journalView.getByTestId('event-new-count');
  await expect(newCount).toBeVisible({ timeout: 10_000 });
  const firstCount = Number((await newCount.textContent())?.match(/\d+/)?.[0]);
  await expect
    .poll(async () => Number((await newCount.textContent())?.match(/\d+/)?.[0]), { timeout: 10_000 })
    .toBeGreaterThan(firstCount);
  expect(await rows.first().getAttribute('data-event'), 'paused: the list does not move').toBe(shown);
  await journalView.getByTestId('event-pause').click();
  await expect(newCount).toHaveCount(0);
  await expect.poll(() => rows.first().getAttribute('data-event')).not.toBe(shown);

  // Let the 2 minutes of activity complete (all denied events received).
  const span = { from: new Date(zero.notBefore - 60_000), to: () => new Date() };
  await expect
    .poll(
      async () =>
        (
          await journal(admin, {
            from: span.from.toISOString(),
            to: span.to().toISOString(),
            kind: 'accessEvents.denied',
          })
        ).length,
      { timeout: Math.max(10_000, zero.notAfter + (seconds + 30) * 1_000 - Date.now()) },
    )
    .toBe(deniedTotal);

  // Step 2: history mode, last 10 minutes, kind accessEvents.denied → only denied events, paging through > 200.
  await journalView.getByTestId('event-mode-history').click();
  const range = journalView.getByTestId('event-range');
  const now = new Date();
  await range
    .locator('input')
    .first()
    .fill(utcInput(new Date(now.getTime() - 10 * 60_000)));
  await range
    .locator('input')
    .nth(1)
    .fill(utcInput(new Date(now.getTime() + 60_000)));
  await journalView.getByTestId('event-filter-kind').fill('accessEvents.denied');
  await journalView.getByTestId('event-apply').click();
  await expect.poll(() => rows.count(), { timeout: 15_000 }).toBeGreaterThan(0);
  const loadMore = journalView.getByTestId('event-load-more');
  let pages = 1;
  let count = await rows.count();
  while (await loadMore.isVisible()) {
    await loadMore.click();
    await expect.poll(() => rows.count()).toBeGreaterThan(count);
    count = await rows.count();
    pages++;
  }
  expect(pages, 'more than one page').toBeGreaterThan(1);
  await expect(rows).toHaveCount(deniedTotal);
  const severities = await rows.evaluateAll((nodes) => [...new Set(nodes.map((n) => n.getAttribute('data-severity')))]);
  expect(severities, 'only denied events (severity warning)').toEqual(['warning']);
  await expect(rows.first().getByTestId('event-title')).toContainText(/denied/i);
  // Holder names masked for the operator, in the list and from the API.
  await expect(journalView).not.toContainText(holder);
  const deniedForOperator = await journal(operator, {
    from: span.from.toISOString(),
    to: span.to().toISOString(),
    kind: 'accessEvents.denied',
  });
  expect(deniedForOperator).toHaveLength(deniedTotal);
  expect(
    deniedForOperator.every((event) => event.masked && text(event.payload['holderName']) !== holder),
    'operator: masked',
  ).toBe(true);
  const deniedForAdmin = await journal(admin, {
    from: span.from.toISOString(),
    to: span.to().toISOString(),
    kind: 'accessEvents.denied',
  });
  expect(
    deniedForAdmin.every((event) => text(event.payload['holderName']) === holder),
    'admin sees names',
  ).toBe(true);

  // Step 3: export CSV → the same rows, names masked for the operator.
  const downloads = await captureDownloads(page);
  await journalView.getByTestId('event-export-csv').click();
  await journalView.getByTestId('event-export-download').click({ timeout: 60_000 });
  await expect.poll(async () => (await downloads()).length, { timeout: 15_000 }).toBe(1);
  const [file] = await downloads();
  expect(file!.name).toBe('events.csv');
  const lines = file!.text.trim().split(/\r?\n/);
  expect(lines.length - 1, 'one CSV row per journal row (plus the header)').toBe(deniedTotal);
  expect(file!.text).not.toContain(holder);
  // Same rows as the journal: time and source of each event (columns Time (UTC), Kind, …, Source, EVT §9).
  const header = lines[0]!.split(',');
  const at = (name: string) => header.indexOf(name);
  const csvRows = lines.slice(1).map((line) => line.split(','));
  expect(
    csvRows.every((cells) => cells[at('Kind')] === 'accessEvents.denied'),
    'only denied rows',
  ).toBe(true);
  expect(
    csvRows.every((cells) => /holderName=•+/.test(cells.join(','))),
    'holder masked in every row',
  ).toBe(true);
  expect(
    csvRows.every(
      (cells) => cells[at('Title')]!.startsWith('Access denied') && cells[at('Title key')]!.endsWith('.title'),
    ),
    'title translated, key beside it',
  ).toBe(true);
  const key = (time: string, source: string) => `${new Date(time).toISOString()} ${source}`;
  expect(csvRows.map((cells) => key(cells[at('Time (UTC)')]!, cells[at('Source')]!)).sort()).toEqual(
    deniedForOperator.map((event) => key(event.receivedTime, event.source!.displayName)).sort(),
  );
});
