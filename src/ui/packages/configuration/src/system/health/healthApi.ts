import type { ApiClient } from '@watchpoint/api-client';
import type { JournalEventDto } from '@watchpoint/operation';

/** Status of an item, a node or the site (HLT §4). */
export type HealthStatus = 'ok' | 'warning' | 'error' | 'unknown';

/** A translatable text from the server: `key` in the `app` namespace and its arguments (K `Message`). */
export interface HealthText {
  key: string;
  args: Record<string, unknown>;
}

export interface HealthMetric {
  name: string;
  value: number;
  unit?: string | null;
  warning?: number | null;
  error?: number | null;
}

export interface HealthItem {
  id: string;
  category: string;
  label: HealthText;
  status: HealthStatus;
  metrics: HealthMetric[];
  message?: HealthText | null;
  helpKey?: string | null;
  at: string;
}

export interface NodeHealth {
  nodeId: string;
  name: string;
  roles: string[];
  status: HealthStatus;
  at?: string | null;
}

export interface Recommendation {
  rule: string;
  severity: HealthStatus;
  action: HealthText;
  evidence: HealthMetric[];
  helpKey: string;
  at: string;
}

/** `GET /api/v1/health` and the live topic's snapshot item. */
export interface HealthSnapshot {
  at: string;
  overall: HealthStatus;
  nodes: NodeHealth[];
  items: HealthItem[];
  recommendations: Recommendation[];
}

/** A delta of the live topic `health` (HLT §9). */
export interface HealthDelta {
  at: string;
  overall: HealthStatus;
  nodes: NodeHealth[];
  changed: HealthItem[];
  removed: string[];
  recommendations: Recommendation[];
}

export interface HistoryPoint {
  node: string;
  metric: string;
  at: string;
  min: number;
  avg: number;
  max: number;
}

export interface ItemHistory {
  item: string;
  bucketMinutes: number;
  points: HistoryPoint[];
}

/** The parts a diagnostic bundle may include (HLT §8). */
export const bundleParts = ['logs', 'metrics', 'config', 'health', 'versions', 'connections', 'cluster'] as const;
export type BundlePart = (typeof bundleParts)[number];

export interface BundleRequest {
  include: BundlePart[];
  from: string;
  to: string;
  redactIps: boolean;
}

export interface BundleEntry {
  path: string;
  bytes: number;
}

export interface BundlePreview {
  id: string;
  entries: BundleEntry[];
  totalBytes: number;
  expiresAt: string;
}

export interface BundleInfo {
  id: string;
  bytes: number;
  createdAt: string;
  expiresAt: string;
}

export interface JobStatus {
  jobId: string;
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  progress: number;
  result?: BundleInfo | null;
  error?: { code: string } | null;
}

/** A threshold rule of `GET/PUT /health/thresholds` (HLT §5). */
export interface ThresholdRule {
  metric: string;
  direction: 'above' | 'below';
  warning?: number | null;
  error?: number | null;
  sustainSeconds: number;
  /** The unit of the thresholds; null or absent for a count. */
  unit?: string | null;
}

/** The site's overrides and the defaults they replace, with the version to save against. */
export interface Thresholds {
  rules: ThresholdRule[];
  defaults: ThresholdRule[];
  etag: string | null;
}

/** Display order of the categories (HLT §5 table). */
export const healthCategories = [
  'node',
  'database',
  'eventLog',
  'pipeline',
  'integrations',
  'video',
  'scripts',
  'files',
  'security',
  'licence',
  'backups',
  'configuration',
  'notifications',
] as const;

const severity: Record<HealthStatus, number> = { ok: 0, unknown: 1, warning: 2, error: 3 };

/** The worse of statuses (error > warning > unknown > ok, as the server ranks them). */
export const worst = (statuses: readonly HealthStatus[]): HealthStatus =>
  statuses.reduce<HealthStatus>((a, b) => (severity[b] > severity[a] ? b : a), 'ok');

/** Applies a live delta to the snapshot the dashboard shows. */
export function applyDelta(snapshot: HealthSnapshot | undefined, delta: HealthDelta): HealthSnapshot {
  const items = new Map((snapshot?.items ?? []).map((item) => [item.id, item]));
  delta.removed.forEach((id) => items.delete(id));
  delta.changed.forEach((item) => items.set(item.id, item));
  return {
    at: delta.at,
    overall: delta.overall,
    nodes: delta.nodes,
    items: [...items.values()],
    recommendations: delta.recommendations,
  };
}

const enc = encodeURIComponent;

/** REST calls of the health dashboard (HLT §8, §9). */
export function healthApi(api: ApiClient) {
  const get = async <T>(path: string): Promise<T> => (await api.send<T>('GET', path)).body;
  return {
    snapshot: () => get<HealthSnapshot>('/api/v1/health'),
    history: (item: string, from: string, to: string) =>
      get<ItemHistory>(`/api/v1/health/history?item=${enc(item)}&from=${enc(from)}&to=${enc(to)}`),
    events: (from: string, to: string) =>
      get<{ items: JournalEventDto[]; nextCursor?: string | null }>(
        `/api/v1/events?from=${enc(from)}&to=${enc(to)}&category=system&kind=health.error,health.warning,health.recovered&limit=200`,
      ),
    thresholds: async (): Promise<Thresholds> => {
      const answer = await api.send<Omit<Thresholds, 'etag'>>('GET', '/api/v1/health/thresholds');
      return { ...answer.body, etag: answer.headers.get('ETag') };
    },
    saveThresholds: async (rules: readonly ThresholdRule[], etag: string | null) => {
      await api.send('PUT', '/api/v1/health/thresholds', {
        body: { rules },
        ...(etag === null ? {} : { headers: { 'If-Match': etag } }),
      });
    },
    preview: async (request: BundleRequest) =>
      (await api.send<BundlePreview>('POST', '/api/v1/health/bundles', { body: request })).body,
    confirm: async (id: string) =>
      (await api.send<JobStatus>('POST', `/api/v1/health/bundles/${enc(id)}/confirm`)).body,
    job: (id: string) => get<JobStatus>(`/api/v1/jobs/${enc(id)}`),
    download: (id: string) => api.download('GET', `/api/v1/health/bundles/${enc(id)}/download`),
  };
}
