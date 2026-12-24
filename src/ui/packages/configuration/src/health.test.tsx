import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { decodeItems, type SubscriptionHandlers } from '@watchpoint/live';
import { expectNoUntranslatedText } from '@watchpoint/testing';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { HealthDelta, HealthItem, HealthSnapshot } from './system/health/healthApi.ts';
import liveBytes from './test-support/health-live.json';
import { renderConfig } from './test-support/fixtures.tsx';

const plain = (text: string | null | undefined) => (text ?? '').replace(/[\u2068\u2069]/g, '');
const nodeId = '11111111-1111-1111-1111-111111111111';
const diskId = 'node.11111111111111111111111111111111.disk.0a1b2c3d';

const item = (
  id: string,
  status: HealthItem['status'],
  label: HealthItem['label'],
  extra: Partial<HealthItem> = {},
): HealthItem => ({
  id,
  category: 'node',
  label,
  status,
  metrics: [],
  at: '2026-12-22T10:00:00Z',
  ...extra,
});

const snapshot = (): HealthSnapshot => ({
  at: '2026-12-22T10:00:00Z',
  overall: 'error',
  nodes: [{ nodeId, name: 'node-a', roles: ['front', 'pipeline'], status: 'error', at: '2026-12-22T10:00:00Z' }],
  items: [
    item(
      'node.11111111111111111111111111111111.cpu',
      'warning',
      { key: 'health.items.cpu', args: { node: 'node-a' } },
      {
        metrics: [{ name: 'node.cpu', value: 82.5, unit: '%', warning: 80, error: 95 }],
        message: null,
        helpKey: 'health.node.cpu',
      },
    ),
    item(
      'db.reachable',
      'error',
      { key: 'health.items.database', args: {} },
      {
        category: 'database',
        message: { key: 'health.messages.databaseUnreachable', args: {} },
      },
    ),
    item('backups.last', 'ok', { key: 'health.items.backup', args: {} }, { category: 'backups' }),
    item('licence', 'unknown', { key: 'health.items.licence', args: {} }, { category: 'licence' }),
    item(diskId, 'ok', { key: 'health.items.disk', args: { node: 'node-a', volume: '/data' } }),
  ],
  recommendations: [
    {
      rule: 'storage.extend',
      severity: 'warning',
      action: { key: 'health.recommendations.storage.extend', args: { item: diskId } },
      evidence: [{ name: 'node.diskDaysToTenPercent', value: 12, unit: 'days', warning: 30 }],
      helpKey: 'health.capacity.storage.extend',
      at: '2026-12-22T09:00:00Z',
    },
  ],
});

const history = {
  item: 'node.11111111111111111111111111111111.cpu',
  bucketMinutes: 5,
  points: [0, 1, 2].map((i) => ({
    node: nodeId,
    metric: 'node.cpu',
    at: `2026-12-22T0${String(i)}:00:00Z`,
    min: 10 + i,
    avg: 20 + i,
    max: 30 + i,
  })),
};

const badgeOf = (element: HTMLElement) => within(element).getByTestId('health-status');

afterEach(() => {
  vi.restoreAllMocks();
});

describe('system health dashboard', () => {
  it('HLT-U-029 statuses rendered with colour, icon and text; live delta; drawer history chart', async () => {
    const h = await renderConfig({
      permissions: ['admin.health.view'],
      initialEntries: ['/config/health'],
      routes: {
        'GET /api/v1/health': () => snapshot(),
        'GET /api/v1/health/items/{id}/history': () => history,
      },
    });
    await screen.findByTestId('health-dashboard');

    // Overall banner: the worst status, as icon + colour + text.
    const overall = badgeOf(screen.getByTestId('health-overall'));
    expect(overall.getAttribute('data-status')).toBe('error');
    expect(overall.className).toContain('bg-wp-state-fault-bg');
    expect(overall.querySelector('svg')).not.toBeNull();
    expect(plain(overall.textContent)).toContain('Error');

    // Every item: the status never shown by colour alone.
    const expected = {
      warning: ['Warning', 'bg-wp-state-warning-bg'],
      error: ['Error', 'bg-wp-state-fault-bg'],
      ok: ['OK', 'bg-wp-state-normal-bg'],
      unknown: ['Unknown', 'bg-wp-state-unknown-bg'],
    } as const;
    const items = screen.getAllByTestId('health-item');
    expect(items).toHaveLength(5);
    for (const element of items) {
      const badge = badgeOf(element);
      const [text, colour] = expected[badge.getAttribute('data-status') as keyof typeof expected];
      expect(plain(badge.textContent)).toContain(text);
      expect(badge.className).toContain(colour);
      expect(badge.querySelector('svg')).not.toBeNull();
    }
    expect(plain(screen.getByTestId('health-category-node').textContent)).toContain('CPU of node-a');
    // An item id in arguments is shown as that item's label.
    expect(plain(screen.getByTestId('health-recommendations').textContent)).toContain(
      'Extend Disk /data of node-a: it will be nearly full soon.',
    );
    expect(plain(screen.getByTestId('health-node').textContent)).toContain('node-a');
    expectNoUntranslatedText(screen.getByTestId('health-dashboard'));

    // A live delta changes an item and the overall status.
    const delta: HealthDelta = {
      at: '2026-12-22T10:00:10Z',
      overall: 'warning',
      nodes: snapshot().nodes,
      changed: [item('db.reachable', 'ok', { key: 'health.items.database', args: {} }, { category: 'database' })],
      removed: ['licence'],
      recommendations: [],
    };
    act(() => h.live.emitDelta('health', delta, 2));
    await waitFor(() =>
      expect(badgeOf(screen.getByTestId('health-overall')).getAttribute('data-status')).toBe('warning'),
    );
    expect(screen.getAllByTestId('health-item')).toHaveLength(4);
    expect(
      within(screen.getByTestId('health-category-database'))
        .getAllByTestId('health-status')[0]
        ?.getAttribute('data-status'),
    ).toBe('ok');
    expect(plain(screen.getByTestId('health-recommendations').textContent)).toContain('No recommendation.');

    // The drawer: metrics with thresholds and the 24-hour chart from the history endpoint.
    const user = userEvent.setup();
    const cpu = screen.getAllByTestId('health-item').find((element) => element.dataset['item']?.endsWith('.cpu'));
    if (cpu === undefined) throw new Error('cpu item missing');
    await user.click(cpu);
    const drawer = await screen.findByTestId('health-drawer');
    expect(plain(within(drawer).getByRole('table').textContent)).toContain('82.5 %');
    const chart = await within(drawer).findByTestId('health-chart');
    expect(chart.getAttribute('data-metric')).toBe('node.cpu');
    expect(chart.getAttribute('data-points')).toBe('3');
    expect(plain(chart.getAttribute('aria-label'))).toBe('CPU over the last 24 hours, from 10 % to 32 %');
    const request = h.server.requests.find((r) => r.url.pathname.endsWith('/history'));
    expect(request?.url.pathname).toBe('/api/v1/health/items/node.11111111111111111111111111111111.cpu/history');
    expect(request?.url.searchParams.get('from')).not.toBeNull();
  });

  it('HLT-U-053 an open dashboard says that access ended', async () => {
    const h = await renderConfig({
      initialEntries: ['/config/health'],
      permissions: ['admin.health.view'],
      routes: { 'GET /api/v1/health': () => snapshot() },
    });
    await screen.findByTestId('health-dashboard');

    act(() => h.live.emitError('health', 'common.forbidden'));

    await screen.findByTestId('config-access-ended');
    expect(screen.queryByTestId('health-dashboard')).toBeNull();
  });

  it('HLT-U-062 follows the live topic as the server writes it', async () => {
    const h = await renderConfig({
      initialEntries: ['/config/health'],
      permissions: ['admin.health.view'],
      routes: { 'GET /api/v1/health': () => snapshot() },
    });
    await screen.findByTestId('health-dashboard');
    const bytes = (text: string) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));
    // The fake hub passes items as they are: decode them as the client does, with what the page asked for.
    const emit = (kind: 'snapshot' | 'delta', text: string) => {
      const handlers = h.live.subscriptions.get('health')?.handlers as unknown as SubscriptionHandlers<
        unknown,
        unknown
      >;
      for (const raw of decodeItems(bytes(text))) {
        if (kind === 'snapshot') {
          h.live.emitSnapshot('health', [handlers.decodeSnapshotItem?.(raw)], 1);
        } else {
          h.live.emitDelta('health', handlers.decodeDeltaItem?.(raw), 2);
        }
      }
    };
    const overall = () => badgeOf(screen.getByTestId('health-overall')).getAttribute('data-status');

    act(() => emit('snapshot', liveBytes.snapshot));
    await waitFor(() => expect(overall()).toBe('ok'));

    act(() => emit('delta', liveBytes.delta));
    await waitFor(() => expect(overall()).toBe('error'));
    expect(screen.getByTestId('health-item').dataset['item']).toBe('node.cpu');
  });

  it('HLT-U-029 hidden without admin.health.view', async () => {
    await renderConfig({
      permissions: ['config.view'],
      initialEntries: ['/config/health'],
      routes: { 'GET /api/v1/health': () => snapshot() },
    });
    await waitFor(() => expect(screen.queryByTestId('health-dashboard')).toBeNull());
    expect(screen.queryByRole('link', { name: 'System health' })).toBeNull();
  });

  it('HLT-U-024 bundle wizard: preview the files, confirm, then download', async () => {
    const created = vi.fn();
    const revoke = vi.fn();
    vi.stubGlobal(
      'URL',
      Object.assign(URL, { createObjectURL: created.mockReturnValue('blob:x'), revokeObjectURL: revoke }),
    );
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    const bundleId = '22222222-2222-2222-2222-222222222222';
    const h = await renderConfig({
      permissions: ['admin.health.view', 'admin.diagnostics.export'],
      initialEntries: ['/config/health'],
      routes: {
        'GET /api/v1/health': () => snapshot(),
        'POST /api/v1/health/bundles': () => ({
          id: bundleId,
          entries: [
            { path: 'manifest.json', bytes: 512 },
            { path: 'logs/node-a.log', bytes: 3 * 1024 * 1024 },
          ],
          totalBytes: 3 * 1024 * 1024 + 512,
          expiresAt: '2026-12-22T10:15:00Z',
        }),
        'POST /api/v1/health/bundles/{id}/confirm': () =>
          new Response(JSON.stringify({ jobId: 'job-1', status: 'running', progress: 0 }), {
            status: 202,
            headers: { 'Content-Type': 'application/json' },
          }),
        'GET /api/v1/jobs/{id}': () => ({
          jobId: 'job-1',
          status: 'succeeded',
          progress: 100,
          result: { id: bundleId, bytes: 1000, createdAt: '2026-12-22T10:01:00Z', expiresAt: '2026-12-29T10:01:00Z' },
        }),
        'GET /api/v1/health/bundles/{id}/download': () =>
          new Response(new Blob(['PK']), {
            headers: { 'Content-Type': 'application/zip', 'Content-Disposition': 'attachment; filename="diag.zip"' },
          }),
      },
    });
    await screen.findByTestId('health-dashboard');
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Diagnostic bundle…' }));
    const wizard = await screen.findByTestId('health-bundle');
    await user.click(within(wizard).getByRole('checkbox', { name: 'Logs' }));
    await user.click(within(wizard).getByRole('button', { name: 'Preview' }));

    const preview = await within(wizard).findByTestId('health-bundle-preview');
    expect(plain(preview.textContent)).toContain('logs/node-a.log');
    expect(plain(preview.textContent)).toContain('Total: 3.0 MB');
    const body = h.server.requests.find((r) => r.method === 'POST' && r.url.pathname === '/api/v1/health/bundles')
      ?.body as {
      include: string[];
      redactIps: boolean;
    };
    expect(body.include).not.toContain('logs');
    expect(body.redactIps).toBe(false);

    await user.click(within(wizard).getByRole('button', { name: 'Build the bundle' }));
    await within(wizard).findByTestId('health-bundle-ready');
    await user.click(within(wizard).getByRole('button', { name: 'Download' }));
    await waitFor(() => expect(click).toHaveBeenCalled());
    expect(h.server.requests.some((r) => r.url.pathname === `/api/v1/health/bundles/${bundleId}/download`)).toBe(true);
  });
});
