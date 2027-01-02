import { useT } from '@watchpoint/i18n';
import { useCallback } from 'react';

/** The metrics that exist once for each quota or queue: `<metric>.<part>`, and where the parts have their names. */
const parted = [
  ['licence.usage', 'config.licence.quota'],
  ['pipeline.sideEffectQueue', 'health.queues'],
] as const;

/** The name of a metric of a health item, with its part when it has one. */
export function useMetricName(): (metric: string) => string {
  const t = useT('app');
  return useCallback(
    (metric) => {
      const found = parted.find(([name]) => metric.startsWith(`${name}.`));
      return found === undefined
        ? t(`health.metrics.${metric}`)
        : `${t(`health.metrics.${found[0]}`)}: ${t(`${found[1]}.${metric.slice(found[0].length + 1)}`)}`;
    },
    [t],
  );
}
