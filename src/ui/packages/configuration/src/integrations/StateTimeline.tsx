import { useQuery } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { cn } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import type { ConnectionEventRecord, ConnectionState, ConnectionStatusRecord } from './integrationsApi.ts';
import { stateTone } from './parts.tsx';
import { integrationKeys, useIntegrationsApi } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** A stretch of time in one state; `unknown` before the first change the server still holds. */
export interface TimelineSegment {
  state: ConnectionState | 'unknown';
  from: number;
  to: number;
}

/** The segments of `[from, to]`: each change lasts until the next one, the last one until `to`. */
export function timelineSegments(
  events: readonly ConnectionEventRecord[],
  status: Pick<ConnectionStatusRecord, 'state' | 'since'>,
  from: number,
  to: number,
): TimelineSegment[] {
  const changes = events
    .map((event) => ({ at: Date.parse(event.at), state: event.state }))
    .filter((change) => change.at <= to)
    .sort((a, b) => a.at - b.at);
  // The current state may be older than the window, or newer than the last recorded change.
  const since = Date.parse(status.since);
  if (since <= to && (changes.at(-1)?.at ?? Number.NEGATIVE_INFINITY) < since) {
    changes.push({ at: since, state: status.state });
  }
  const segments: TimelineSegment[] = [];
  const add = (state: TimelineSegment['state'], start: number, end: number) => {
    const last = segments.at(-1);
    if (end <= start) {
      return;
    }
    if (last?.state === state) {
      last.to = end;
    } else {
      segments.push({ state, from: start, to: end });
    }
  };
  add('unknown', from, Math.min(changes[0]?.at ?? to, to));
  changes.forEach((change, index) => {
    add(change.state, Math.max(change.at, from), changes[index + 1]?.at ?? to);
  });
  return segments;
}

const fills = {
  good: 'bg-wp-state-normal',
  info: 'bg-wp-state-maintenance',
  warning: 'bg-wp-state-warning',
  bad: 'bg-wp-state-alarm',
  off: 'bg-wp-state-disabled',
} as const;

const fillOf = (state: TimelineSegment['state']) =>
  state === 'unknown' ? 'border border-dashed border-wp-border' : fills[stateTone(state)];

const ranges = [1, 24, 24 * 7] as const;

/** The states of a connection over time (UIF §7.3): one bar, its legend and the changes as a table. */
export function StateTimeline(props: { connectionId: string; status: ConnectionStatusRecord }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const [hours, setHours] = useState<number>(24);
  const { connectionId, status } = props;
  const query = useQuery({
    // A state change moves `since`: the changes are then read again.
    queryKey: [...integrationKeys.events(connectionId, hours), status.since],
    queryFn: async () => {
      const to = Date.now();
      const from = to - hours * 3_600_000;
      return {
        from,
        to,
        events: await integrations.events(connectionId, new Date(from).toISOString(), new Date(to).toISOString()),
      };
    },
  });
  const data = query.data;
  const segments = useMemo(
    () => (data === undefined ? [] : timelineSegments(data.events, status, data.from, data.to)),
    [data, status],
  );
  const time = (at: number | string) =>
    formatDateTime(typeof at === 'number' ? new Date(at) : at, { culture, timeZone, style: 'short' });
  const label = (state: TimelineSegment['state']) => t(`config.integrations.states.${state}`);
  const describe = (segment: TimelineSegment) =>
    t('config.integrations.timeline.segment', {
      state: label(segment.state),
      from: time(segment.from),
      to: time(segment.to),
    });
  const legend = [...new Set(segments.map((segment) => segment.state))];
  return (
    <section aria-label={t('config.integrations.timeline.title')} className="flex flex-col gap-2">
      <header className="flex items-center gap-3">
        <h2 className="font-medium">{t('config.integrations.timeline.title')}</h2>
        <select
          aria-label={t('config.integrations.timeline.range')}
          className="rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm"
          value={hours}
          onChange={(event) => {
            setHours(Number(event.target.value));
          }}
        >
          {ranges.map((range) => (
            <option key={range} value={range}>
              {t('config.integrations.timeline.hours', { hours: range })}
            </option>
          ))}
        </select>
      </header>
      {query.error === null ? null : <PageError error={query.error} />}
      {data === undefined ? null : (
        <>
          <ol className="flex h-5 w-full gap-0.5" data-testid="state-timeline">
            {segments.map((segment) => (
              <li
                key={segment.from}
                data-state={segment.state}
                title={describe(segment)}
                aria-label={describe(segment)}
                className={cn('h-full min-w-0.5 rounded-sm', fillOf(segment.state))}
                style={{ flexGrow: segment.to - segment.from, flexBasis: 0 }}
              />
            ))}
          </ol>
          <div className="flex justify-between text-xs text-wp-text-muted">
            <span>{time(data.from)}</span>
            <span>{time(data.to)}</span>
          </div>
          <ul className="flex flex-wrap gap-3 text-xs" data-testid="timeline-legend">
            {legend.map((state) => (
              <li key={state} className="flex items-center gap-1">
                <span aria-hidden="true" className={cn('inline-block size-3 rounded-sm', fillOf(state))} />
                {label(state)}
              </li>
            ))}
          </ul>
          <details className="text-sm">
            <summary>{t('config.integrations.timeline.changes', { count: data.events.length })}</summary>
            <table className="mt-1 w-full">
              <thead>
                <tr className="text-start text-xs text-wp-text-muted">
                  <th scope="col" className="text-start font-normal">
                    {t('config.integrations.timeline.at')}
                  </th>
                  <th scope="col" className="text-start font-normal">
                    {t('config.integrations.status.state')}
                  </th>
                  <th scope="col" className="text-start font-normal">
                    {t('config.integrations.status.reason')}
                  </th>
                </tr>
              </thead>
              <tbody>
                {data.events.map((event, index) => (
                  <tr key={index}>
                    <td>{time(event.at)}</td>
                    <td>{label(event.state)}</td>
                    <td>{texts.message(event.reason)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </details>
        </>
      )}
    </section>
  );
}
