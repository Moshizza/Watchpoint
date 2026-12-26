import { useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { accessEndedReason, decodeJsonItem, useLiveSubscription } from '@watchpoint/live';
import { useOperation, usePermissions } from '@watchpoint/operation';
import { cn, STATE_ICONS, type OverallState } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { ConfigPage } from '../../shared/ConfigPage.tsx';
import { Dialog, buttonClass } from '../../shared/Dialog.tsx';
import { BundleWizard } from './BundleWizard.tsx';
import { RelatedEvents } from './RelatedEvents.tsx';
import { HealthPoint, Sparkline } from './Sparkline.tsx';
import { ThresholdsEditor } from './ThresholdsEditor.tsx';
import {
  applyDelta,
  healthApi,
  healthCategories,
  worst,
  type HealthDelta,
  type HealthItem,
  type HealthMetric,
  type HealthSnapshot,
  type HealthStatus,
  type HealthText,
  type HistoryPoint,
  type NodeHealth,
  type Recommendation,
} from './healthApi.ts';

/** Path of the dashboard under the configuration side. */
export const healthPath = '/config/health';

const snapshotKey = ['health', 'snapshot'] as const;

/** Status → the shared state palette and icon (UIC): never colour alone, always icon and text too. */
const paletteOf: Record<HealthStatus, OverallState> = {
  ok: 'normal',
  warning: 'warning',
  error: 'fault',
  unknown: 'unknown',
};

/** A status as icon, colour and text (HLT-U-029). */
export function HealthStatusBadge(props: { status: HealthStatus; className?: string }) {
  const t = useT('app');
  const state = paletteOf[props.status];
  const Icon = STATE_ICONS[state];
  return (
    <span
      data-testid="health-status"
      data-status={props.status}
      className={cn(
        'inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-xs font-medium',
        state === 'normal' && 'border-wp-state-normal bg-wp-state-normal-bg text-wp-state-normal-fg',
        state === 'warning' && 'border-wp-state-warning bg-wp-state-warning-bg text-wp-state-warning-fg',
        state === 'fault' && 'border-wp-state-fault bg-wp-state-fault-bg text-wp-state-fault-fg',
        state === 'unknown' && 'border-wp-state-unknown bg-wp-state-unknown-bg text-wp-state-unknown-fg',
        props.className,
      )}
    >
      <Icon className="h-3.5 w-3.5 shrink-0" aria-hidden="true" />
      <span>{t(`health.status.${props.status}`)}</span>
    </span>
  );
}

const isoDate = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Translates a server text: dates in the user's zone, node ids as node names, item ids as the items' labels. */
function useHealthText(nodes: readonly NodeHealth[], items: readonly HealthItem[]) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const translate = (text: HealthText | null | undefined, nested: boolean): string => {
    if (text === null || text === undefined) {
      return '';
    }
    const args = Object.fromEntries(
      Object.entries(text.args).map(([name, value]) => {
        const labelled = nested || typeof value !== 'string' ? undefined : items.find((item) => item.id === value);
        if (labelled !== undefined) {
          return [name, translate(labelled.label, true)];
        }
        if (typeof value === 'string' && isoDate.test(value)) {
          return [name, formatDateTime(value, { culture, timeZone, style: 'short' })];
        }
        if (typeof value === 'string' && uuid.test(value)) {
          return [name, nodes.find((node) => node.nodeId.toLowerCase() === value.toLowerCase())?.name ?? value];
        }
        return [name, value ?? ''];
      }),
    );
    return t(text.key, args);
  };
  return (text: HealthText | null | undefined) => translate(text, false);
}

/** A metric value with its unit, in the user's culture. */
function useMetricValue() {
  const { culture } = useCulture();
  return (value: number | null | undefined, unit?: string | null): string =>
    value === null || value === undefined
      ? '—'
      : formatNumber(value, { culture, ...(unit === null || unit === undefined ? {} : { unit }) });
}

/** The cluster snapshot: `GET /health`, then the live topic `health` (snapshot and deltas every 10 s). */
export function useHealthSnapshot() {
  const { api } = useOperation();
  const queryClient = useQueryClient();
  const health = useMemo(() => healthApi(api), [api]);
  const query = useQuery({ queryKey: snapshotKey, queryFn: health.snapshot });
  const [accessEnded, setAccessEnded] = useState(false);
  useLiveSubscription<HealthSnapshot, HealthDelta>(
    'health',
    {},
    {
      decodeSnapshotItem: (raw) => decodeJsonItem<HealthSnapshot>(raw),
      decodeDeltaItem: (raw) => decodeJsonItem<HealthDelta>(raw),
      onSnapshot: (items) => {
        setAccessEnded(false);
        const latest = items.at(-1);
        if (latest !== undefined) {
          queryClient.setQueryData(snapshotKey, latest);
        }
      },
      onDelta: (delta) => {
        queryClient.setQueryData<HealthSnapshot>(snapshotKey, (current) => applyDelta(current, delta));
      },
      onResync: () => {
        void queryClient.invalidateQueries({ queryKey: snapshotKey });
      },
      onError: (error) => {
        if (error.code === accessEndedReason) {
          setAccessEnded(true);
        }
      },
    },
  );
  return { ...query, accessEnded };
}

/** `/config/health`: the system health dashboard (HLT §9); on the operation side it is read-only. */
export function HealthPage(props: { readOnly?: boolean }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const snapshot = useHealthSnapshot();
  const [selected, setSelected] = useState<string>();
  const [bundle, setBundle] = useState(false);
  const [thresholds, setThresholds] = useState(false);
  const permissions = usePermissions();
  const mayEdit = props.readOnly !== true && permissions.has('config.system.health');
  const data = snapshot.data;
  const nodes = data?.nodes ?? [];
  const text = useHealthText(nodes, data?.items ?? []);
  const item = data?.items.find((candidate) => candidate.id === selected);
  return (
    <ConfigPage
      path={healthPath}
      title={t('config.sections.health')}
      error={snapshot.error ?? undefined}
      accessEnded={snapshot.accessEnded}
      toolbar={
        props.readOnly === true ? null : (
          <>
            {mayEdit ? (
              <button type="button" className={buttonClass} onClick={() => setThresholds(true)}>
                {t('health.ui.thresholds.open')}
              </button>
            ) : null}
            <button type="button" className={buttonClass} onClick={() => setBundle(true)}>
              {t('health.ui.bundle.open')}
            </button>
          </>
        )
      }
    >
      {data === undefined ? null : (
        <div className="flex flex-col gap-4 overflow-auto" data-testid="health-dashboard">
          <div
            role="status"
            data-testid="health-overall"
            className="flex items-center gap-3 rounded border border-wp-border p-3"
          >
            <HealthStatusBadge status={data.overall} />
            <span className="font-medium">
              {t('health.ui.overall', { status: t(`health.status.${data.overall}`) })}
            </span>
            <span className="ms-auto text-xs text-wp-text-muted">
              {t('health.ui.updated', { at: formatDateTime(data.at, { culture, timeZone, style: 'medium' }) })}
            </span>
          </div>
          <NodesPanel nodes={nodes} items={data.items} />
          <CategoriesGrid items={data.items} text={text} onSelect={setSelected} />
          <RecommendationsPanel recommendations={data.recommendations} text={text} />
        </div>
      )}
      {item === undefined ? null : <ItemDrawer item={item} text={text} onClose={() => setSelected(undefined)} />}
      {bundle ? <BundleWizard onClose={() => setBundle(false)} /> : null}
      {thresholds ? <ThresholdsEditor onClose={() => setThresholds(false)} /> : null}
    </ConfigPage>
  );
}

const itemId = (node: NodeHealth, suffix: string) => `node.${node.nodeId.replaceAll('-', '')}.${suffix}`;

/** The fullest data volume of a node: its free space and how it moved. */
function DiskOf(props: { node: NodeHealth; items: readonly HealthItem[] }) {
  const t = useT('app');
  const value = useMetricValue();
  const free = props.items
    .filter((item) => item.id.startsWith(itemId(props.node, 'disk.')))
    .flatMap((item) =>
      item.metrics.filter((metric) => metric.name === 'node.diskFree').map((metric) => ({ id: item.id, metric })),
    )
    .sort((a, b) => a.metric.value - b.metric.value)[0];
  return free === undefined ? null : (
    <div className="flex flex-col text-xs">
      <span className="flex justify-between">
        <span>{t('health.metrics.node.diskFree')}</span>
        <span>{value(free.metric.value, free.metric.unit)}</span>
      </span>
      <Sparkline item={free.id} metric="node.diskFree" unit={free.metric.unit} />
    </div>
  );
}

function NodesPanel(props: { nodes: readonly NodeHealth[]; items: readonly HealthItem[] }) {
  const t = useT('app');
  const value = useMetricValue();
  const metricOf = (node: NodeHealth, suffix: string, metric: string) =>
    props.items
      .find((item) => item.id === itemId(node, suffix))
      ?.metrics.find((candidate) => candidate.name === metric);
  return (
    <section aria-labelledby="health-nodes" className="flex flex-col gap-2">
      <h2 id="health-nodes" className="font-semibold">
        {t('health.ui.nodes')}
      </h2>
      <ul className="grid grid-cols-[repeat(auto-fill,minmax(14rem,1fr))] gap-2">
        {props.nodes.map((node) => (
          <li
            key={node.nodeId}
            data-testid="health-node"
            className="flex flex-col gap-1 rounded border border-wp-border p-2"
          >
            <div className="flex items-center gap-2">
              <bdi className="font-medium">{node.name}</bdi>
              <HealthStatusBadge status={node.status} className="ms-auto" />
            </div>
            <span className="text-xs text-wp-text-muted">
              {node.at === null || node.at === undefined
                ? t('health.ui.neverSeen')
                : t('health.ui.roles', { roles: node.roles.join(', ') })}
            </span>
            {(
              [
                ['cpu', 'node.cpu'],
                ['memory', 'node.memory'],
                ['load', 'node.connections'],
              ] as const
            ).map(([suffix, name]) => {
              const metric = metricOf(node, suffix, name);
              return metric === undefined ? null : (
                <div key={name} className="flex flex-col text-xs">
                  <span className="flex justify-between">
                    <span>{t(`health.metrics.${name}`)}</span>
                    <span>{value(metric.value, metric.unit)}</span>
                  </span>
                  {suffix === 'load' ? null : (
                    <Sparkline item={itemId(node, suffix)} metric={name} unit={metric.unit} />
                  )}
                </div>
              );
            })}
            <DiskOf node={node} items={props.items} />
          </li>
        ))}
      </ul>
    </section>
  );
}

function CategoriesGrid(props: {
  items: readonly HealthItem[];
  text: (text: HealthText | null | undefined) => string;
  onSelect: (id: string) => void;
}) {
  const t = useT('app');
  const present = healthCategories.filter((category) => props.items.some((item) => item.category === category));
  return (
    <div className="grid grid-cols-[repeat(auto-fill,minmax(20rem,1fr))] gap-3">
      {present.map((category) => {
        const items = props.items.filter((item) => item.category === category);
        return (
          <section
            key={category}
            data-testid={`health-category-${category}`}
            aria-labelledby={`health-category-${category}`}
            className="flex flex-col gap-2 rounded border border-wp-border p-3"
          >
            <header className="flex items-center gap-2">
              <h2 id={`health-category-${category}`} className="font-semibold">
                {t(`health.categories.${category}`)}
              </h2>
              <HealthStatusBadge status={worst(items.map((item) => item.status))} className="ms-auto" />
            </header>
            <ul className="flex flex-col gap-1">
              {items.map((item) => (
                <li key={item.id}>
                  <button
                    type="button"
                    data-testid="health-item"
                    data-item={item.id}
                    onClick={() => props.onSelect(item.id)}
                    className="flex w-full items-center gap-2 rounded px-1 py-0.5 text-start text-sm hover:bg-wp-surface-raised"
                  >
                    <HealthStatusBadge status={item.status} />
                    <span className="flex-1">{props.text(item.label)}</span>
                  </button>
                </li>
              ))}
            </ul>
          </section>
        );
      })}
    </div>
  );
}

function RecommendationsPanel(props: {
  recommendations: readonly Recommendation[];
  text: (text: HealthText | null | undefined) => string;
}) {
  const t = useT('app');
  return (
    <section
      aria-labelledby="health-recommendations"
      className="flex flex-col gap-2"
      data-testid="health-recommendations"
    >
      <h2 id="health-recommendations" className="font-semibold">
        {t('health.ui.recommendations')}
      </h2>
      {props.recommendations.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('health.ui.noRecommendations')}</p>
      ) : (
        <ul className="flex flex-col gap-2">
          {props.recommendations.map((recommendation) => (
            <li key={`${recommendation.rule}-${props.text(recommendation.action)}`} className="flex items-start gap-2">
              <HealthStatusBadge status={recommendation.severity} />
              <div className="flex flex-col">
                <span>{props.text(recommendation.action)}</span>
                <MetricsList metrics={recommendation.evidence} caption={t('health.ui.evidence')} compact />
              </div>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

function MetricsList(props: { metrics: readonly HealthMetric[]; caption: string; compact?: boolean }) {
  const t = useT('app');
  const value = useMetricValue();
  if (props.metrics.length === 0) {
    return null;
  }
  return (
    <table className={cn('text-sm', props.compact === true ? 'text-xs text-wp-text-muted' : 'w-full')}>
      <caption className={props.compact === true ? 'sr-only' : 'text-start font-medium'}>{props.caption}</caption>
      <thead className={props.compact === true ? 'sr-only' : undefined}>
        <tr>
          <th scope="col" className="text-start">
            {t('health.ui.metric')}
          </th>
          <th scope="col" className="text-end">
            {t('health.ui.value')}
          </th>
          <th scope="col" className="text-end">
            {t('health.ui.warningAt')}
          </th>
          <th scope="col" className="text-end">
            {t('health.ui.errorAt')}
          </th>
        </tr>
      </thead>
      <tbody>
        {props.metrics.map((metric) => (
          <tr key={metric.name}>
            <th scope="row" className="pe-3 text-start font-normal">
              {t(`health.metrics.${metric.name}`)}
            </th>
            <td className="text-end">{value(metric.value, metric.unit)}</td>
            <td className="text-end">
              {metric.warning === null || metric.warning === undefined ? '' : value(metric.warning, metric.unit)}
            </td>
            <td className="text-end">
              {metric.error === null || metric.error === undefined ? '' : value(metric.error, metric.unit)}
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function ItemDrawer(props: {
  item: HealthItem;
  text: (text: HealthText | null | undefined) => string;
  onClose: () => void;
}) {
  const t = useT('app');
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const { item } = props;
  const range = useMemo(() => {
    const to = new Date();
    return { from: new Date(to.getTime() - 24 * 3_600_000).toISOString(), to: to.toISOString() };
  }, []);
  const history = useQuery({
    queryKey: ['health', 'history', item.id, range.from],
    queryFn: () => health.history(item.id, range.from, range.to),
  });
  const series = useMemo(() => {
    const byMetric = new Map<string, HistoryPoint[]>();
    (history.data?.points ?? []).forEach((point) => {
      byMetric.set(point.metric, [...(byMetric.get(point.metric) ?? []), point]);
    });
    return [...byMetric.entries()];
  }, [history.data]);
  return (
    <Dialog title={props.text(item.label)} onClose={props.onClose} testId="health-drawer" wide>
      <div className="flex items-center gap-2">
        <HealthStatusBadge status={item.status} />
        {item.message === null || item.message === undefined ? null : (
          <p data-testid="health-message">{props.text(item.message)}</p>
        )}
      </div>
      <MetricsList metrics={item.metrics} caption={t('health.ui.metrics')} />
      <section aria-label={t('health.ui.history')} className="flex flex-col gap-2">
        <h3 className="font-medium">{t('health.ui.history')}</h3>
        {history.isPending ? null : history.isError ? (
          <p role="alert" className="text-sm text-wp-state-fault-fg">
            {t('health.ui.historyFailed')}
          </p>
        ) : series.length === 0 ? (
          <p className="text-sm text-wp-text-muted">{t('health.ui.noHistory')}</p>
        ) : (
          series.map(([metric, points]) => (
            <HistoryChart
              key={metric}
              metric={metric}
              points={points}
              unit={item.metrics.find((m) => m.name === metric)?.unit}
            />
          ))
        )}
      </section>
      <RelatedEvents item={item.id} />
      {item.helpKey === null || item.helpKey === undefined ? null : (
        <a
          href={`/docs/${item.helpKey.replaceAll('.', '/')}`}
          target="_blank"
          rel="noreferrer"
          className="text-sm underline"
        >
          {t('health.ui.help')}
        </a>
      )}
    </Dialog>
  );
}

/** A 24-hour line of the bucket averages with the min–max band, accessible through its label. */
export function HistoryChart(props: {
  metric: string;
  points: readonly HistoryPoint[];
  unit?: string | null | undefined;
}) {
  const t = useT('app');
  const value = useMetricValue();
  const width = 480;
  const height = 80;
  const times = props.points.map((point) => new Date(point.at).getTime());
  const start = Math.min(...times);
  const span = Math.max(Math.max(...times) - start, 1);
  const low = Math.min(...props.points.map((point) => point.min));
  const high = Math.max(...props.points.map((point) => point.max));
  const range = Math.max(high - low, 1e-9);
  // One point has no extent in time, nor maybe in value: it stands in the middle.
  const single = props.points.length === 1;
  const x = (at: string) => (single ? width / 2 : ((new Date(at).getTime() - start) / span) * width);
  const y = (v: number) => (single && high === low ? height / 2 : height - ((v - low) / range) * height);
  const line = props.points.map((point) => `${x(point.at).toFixed(1)},${y(point.avg).toFixed(1)}`).join(' ');
  const band = [
    ...props.points.map((point) => `${x(point.at).toFixed(1)},${y(point.max).toFixed(1)}`),
    ...[...props.points].reverse().map((point) => `${x(point.at).toFixed(1)},${y(point.min).toFixed(1)}`),
  ].join(' ');
  const label = t('health.ui.chart', {
    metric: t(`health.metrics.${props.metric}`),
    min: value(low, props.unit),
    max: value(high, props.unit),
  });
  return (
    <figure className="flex flex-col gap-1">
      <figcaption className="text-xs">{t(`health.metrics.${props.metric}`)}</figcaption>
      <svg
        role="img"
        aria-label={label}
        data-testid="health-chart"
        data-metric={props.metric}
        data-points={props.points.length}
        viewBox={`0 0 ${String(width)} ${String(height)}`}
        className="h-20 w-full text-wp-accent"
        preserveAspectRatio="none"
      >
        <polygon points={band} className="fill-current opacity-20" />
        <polyline points={line} className="fill-none stroke-current" strokeWidth={1.5} />
        {props.points.map((point) => (single ? <HealthPoint key={point.at} x={x(point.at)} y={y(point.avg)} /> : null))}
      </svg>
    </figure>
  );
}
