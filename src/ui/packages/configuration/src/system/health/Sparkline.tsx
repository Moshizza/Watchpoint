import { useQuery } from '@tanstack/react-query';
import { formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import { healthApi } from './healthApi.ts';
import { useMetricName } from './metricName.ts';

const hours = 6;
const bucket = 5 * 60_000;

/** A lone point of a chart: a zero-length line with round ends stays round when the chart is stretched. */
export function HealthPoint(props: { x: number; y: number }) {
  return (
    <line
      data-testid="health-point"
      x1={props.x}
      y1={props.y}
      x2={props.x}
      y2={props.y}
      className="stroke-current"
      strokeWidth={5}
      strokeLinecap="round"
      vectorEffect="non-scaling-stroke"
    />
  );
}

/** The last six hours of one metric as a small line, with its range as the accessible name (HLT §9). */
export function Sparkline(props: { item: string; metric: string; unit?: string | null | undefined }) {
  const t = useT('app');
  const metricName = useMetricName();
  const { culture } = useCulture();
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const history = useQuery({
    queryKey: ['health', 'sparkline', props.item],
    queryFn: () => {
      const to = new Date();
      return health.history(props.item, new Date(to.getTime() - hours * 3_600_000).toISOString(), to.toISOString());
    },
    refetchInterval: bucket,
    staleTime: bucket,
  });
  const points = (history.data?.points ?? []).filter((point) => point.metric === props.metric);
  if (points.length === 0) {
    return null;
  }
  const values = points.map((point) => point.avg);
  const low = Math.min(...values);
  const range = Math.max(Math.max(...values) - low, 1e-9);
  const single = values.length === 1;
  const line = values
    .map(
      (v, i) =>
        `${((i / Math.max(values.length - 1, 1)) * 100).toFixed(1)},${(19 - ((v - low) / range) * 18).toFixed(1)}`,
    )
    .join(' ');
  const format = (value: number) =>
    formatNumber(value, {
      culture,
      ...(props.unit === null || props.unit === undefined ? {} : { unit: props.unit }),
    });
  return (
    // SVG coordinates are not mirrored: time runs from left to right in every language, like the drawer's chart.
    <svg
      role="img"
      aria-label={t('health.ui.sparkline', {
        metric: metricName(props.metric),
        min: format(low),
        max: format(Math.max(...values)),
      })}
      data-testid="health-sparkline"
      data-metric={props.metric}
      viewBox="0 0 100 20"
      preserveAspectRatio="none"
      className="h-5 w-full text-wp-accent"
    >
      <polyline
        points={line}
        className="fill-none stroke-current"
        strokeWidth={1.5}
        vectorEffect="non-scaling-stroke"
      />
      {single ? <HealthPoint x={50} y={10} /> : null}
    </svg>
  );
}
