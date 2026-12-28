import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import type { AggregateCounts } from '@watchpoint/live';
import { StateBadge } from '@watchpoint/ui';
import { useEffect, useMemo, useRef, useState } from 'react';

import { useAlarms } from '../alarms/AlarmsContext.tsx';
import { bandColours } from '../alarms/AlarmRow.tsx';
import { compareAlarms, isUnacknowledged } from '../alarms/model.ts';
import { useAlarmText } from '../alarms/text.ts';
import { useOperation } from '../app/context.tsx';
import { useLiveEvents } from '../events/hooks.ts';
import { useEventTitle } from '../events/EventRow.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { toBadgeState } from '../shared/states.ts';
import { TabLink } from '../shell/TabLink.tsx';
import type { DrawItem } from './drawList.ts';
import type { LiveLook } from './looks.ts';
import type { PlanStage } from './stage.ts';
import type { Trend } from './series.ts';
import { mayShow, type Series, type Widget } from './widgets.ts';

type Range = { readonly min: number; readonly max: number };

/** The most alarms one list shows. */
const listed = 20;

/**
 * The widgets of a plan, each over its box, moving and scaling with the drawing. One transform of their common layer
 * follows the view, set without drawing anything again; a plan without widgets follows nothing.
 */
export function Widgets(props: {
  items: readonly DrawItem[];
  looks: ReadonlyMap<string, LiveLook>;
  stage: PlanStage | undefined;
  counts: ReadonlyMap<string, AggregateCounts>;
  trends: ReadonlyMap<string, Trend>;
  ranges: ReadonlyMap<string, Range>;
}) {
  const layer = useRef<HTMLDivElement>(null);
  const { items, looks } = props;
  // They lie over the drawing, which hides what its rules hide: so do they.
  const widgets = useMemo(
    () => items.filter((i) => i.widget !== undefined && looks.get(i.id)?.visible !== false),
    [items, looks],
  );
  /** Those whose zoom range holds the zoom of now, by id. */
  const [near, setNear] = useState<ReadonlySet<string>>(new Set());
  const stage = widgets.length === 0 ? undefined : props.stage;
  const t = useT('app');
  useEffect(
    () =>
      stage?.follow((view) => {
        const element = layer.current;
        if (element !== null) {
          element.hidden = view === undefined;
          if (view !== undefined) {
            element.style.transform = `translate(${String(view.x)}px, ${String(view.y)}px) scale(${String(view.scale)})`;
          }
        }
        const { scale } = view ?? {};
        const now = widgets.flatMap((i) =>
          scale !== undefined && scale >= i.minZoom && scale <= i.maxZoom ? [i.id] : [],
        );
        // The same set while nothing comes or goes: moving the view draws nothing again.
        setNear((before) => (before.size === now.length && now.every((id) => before.has(id)) ? before : new Set(now)));
      }),
    [stage, widgets],
  );
  if (widgets.length === 0) {
    return null;
  }
  return (
    <div className="pointer-events-none absolute inset-0 overflow-hidden" dir="ltr">
      <div ref={layer} hidden className="absolute start-0 top-0 origin-top-left">
        {widgets.map((item) => {
          const [frame] = item.shapes;
          return item.widget === undefined || frame?.draw !== 'rect' || !near.has(item.id) ? null : (
            <div
              key={item.id}
              className="pointer-events-auto absolute origin-top-left overflow-auto p-1 text-sm"
              style={{
                left: item.placement.x,
                top: item.placement.y,
                width: frame.w,
                height: frame.h,
                transform: `scale(${String(item.placement.scale)})`,
              }}
            >
              {item.widget.kind === 'chart' ? (
                <Chart
                  title={item.label || t('synoptics.widget.chart')}
                  series={item.widget.series}
                  lines={item.widget.series.map((_, i) => props.trends.get(`${item.id}/${String(i)}`))}
                  range={props.ranges.get(item.id)}
                />
              ) : (
                <One widget={item.widget} label={item.label} counts={props.counts} />
              )}
            </div>
          );
        })}
      </div>
    </div>
  );
}

function One(props: {
  widget: Exclude<Widget, { kind: 'chart' }>;
  label: string;
  counts: ReadonlyMap<string, AggregateCounts>;
}) {
  const t = useT('app');
  const { extensions } = useOperation();
  const { dir } = useCulture();
  const widget = props.widget;
  const body =
    widget.kind === 'clock' ? (
      <Clock />
    ) : widget.kind === 'counters' ? (
      <Counters counts={props.counts.get(widget.location)} />
    ) : widget.kind === 'alarms' && extensions.some((e) => e.id === 'alarms') ? (
      <Alarms devices={widget.devices} locations={widget.locations} />
    ) : widget.kind === 'events' ? (
      <Events devices={widget.devices} locations={widget.locations} />
    ) : widget.kind === 'web' ? (
      <WebPage url={widget.url} title={props.label || t('synoptics.widget.web')} />
    ) : (
      <p className="text-wp-text-muted">{t(widget.kind === 'video' ? 'synoptics.noVideo' : 'synoptics.later')}</p>
    );
  return (
    <section dir={dir} aria-label={props.label || t(`synoptics.widget.${widget.kind}`)}>
      {body}
    </section>
  );
}

/** Another site in a box of its own: scripts yes, but no way out of the frame and nothing of ours. */
function WebPage({ url, title }: { url: string; title: string }) {
  const t = useT('app');
  const list = useApiQuery<{ items: string[] }>('/api/v1/synoptics/web-addresses');
  if (list.data === undefined) {
    return <p role="status">{t('synoptics.loading')}</p>;
  }
  return mayShow(url, list.data.items, window.location.origin) ? (
    <iframe
      className="h-full w-full border-0"
      title={title}
      src={url}
      sandbox="allow-scripts allow-forms"
      referrerPolicy="no-referrer"
    />
  ) : (
    <p className="text-wp-text-muted">{t('synoptics.webNotAllowed')}</p>
  );
}

function Clock() {
  const { culture } = useCulture();
  // The site's time: what happens in the building is told in its own zone.
  const site = useApiQuery<{ defaultTimezone?: string }>('/api/v1/site');
  const [now, setNow] = useState(() => new Date());
  useEffect(() => {
    const timer = setInterval(() => {
      setNow(new Date());
    }, 1_000);
    return () => {
      clearInterval(timer);
    };
  }, []);
  const zone = site.data?.defaultTimezone;
  return (
    <time className="text-xl" dateTime={now.toISOString()}>
      {new Intl.DateTimeFormat(culture, { timeStyle: 'medium', ...(zone ? { timeZone: zone } : {}) }).format(now)}
    </time>
  );
}

/** Counts per state of a place; nothing while they are not known. */
function Counters({ counts }: { counts: AggregateCounts | undefined }) {
  const t = useT('app');
  if (counts === undefined) {
    return <StateBadge state="unknown" />;
  }
  const present = Object.entries(counts.byState).filter(([, n]) => n > 0);
  return present.length === 0 ? (
    <p className="text-wp-text-muted">{t('synoptics.noDevices')}</p>
  ) : (
    <ul>
      {present.map(([state, n]) => (
        <li key={state} className="flex items-center justify-between gap-2">
          <StateBadge state={toBadgeState(state as Parameters<typeof toBadgeState>[0])} />
          <span>{n}</span>
        </li>
      ))}
    </ul>
  );
}

function Alarms({ devices, locations }: { devices: readonly string[]; locations: readonly string[] }) {
  const t = useT('app');
  const api = useApiClient();
  const { live, open: show } = useAlarms();
  const { title, band, state } = useAlarmText();
  const stale = useLiveStale();
  const open = [...live.items.keys()].sort().join();
  // Which alarms are in a place only the server knows: asked again when the open alarms change.
  const there = useQuery({
    queryKey: ['synoptic-alarms-in', locations, open],
    queryFn: () =>
      api.request(
        'GET',
        `/api/v1/alarms?${locations.map((id) => `location=${encodeURIComponent(id)}`).join('&')}`,
      ) as Promise<readonly { id: string }[]>,
    enabled: locations.length > 0 && live.ready,
    placeholderData: keepPreviousData,
    gcTime: 0,
  });
  if (there.error !== null && locations.length > 0) {
    return <p role="status">{t('synoptics.notRead')}</p>;
  }
  if (!live.ready || (locations.length > 0 && there.data === undefined)) {
    return <p role="status">{t('synoptics.loading')}</p>;
  }
  const within = locations.length === 0 ? undefined : new Set(there.data?.map((a) => a.id));
  const alarms = [...live.items.values()]
    .filter((a) => devices.length === 0 || (a.device !== null && devices.includes(a.device)))
    .filter((a) => within === undefined || within.has(a.id))
    .sort(compareAlarms)
    .slice(0, listed);
  return (
    <>
      {/* An old list without a word would be read as the alarms of now. */}
      {stale ? <StaleNote /> : null}
      {alarms.length === 0 ? (
        <p className="text-wp-text-muted">{t('alarms.empty')}</p>
      ) : (
        <ul>
          {alarms.map((alarm) => (
            <li key={alarm.id}>
              <button
                type="button"
                className={`flex w-full items-center gap-1 text-start hover:bg-wp-surface-raised ${
                  isUnacknowledged(alarm) ? 'font-semibold' : ''
                }`}
                onClick={() => show(alarm.id)}
              >
                <span aria-hidden="true" className={`h-4 w-1 ${bandColours[alarm.band] ?? 'bg-slate-300'}`} />
                <span>{band(alarm.band)}</span>
                <span className="truncate">{title(alarm)}</span>
                <span className="ms-auto text-wp-text-muted">{state(alarm.state)}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
    </>
  );
}

/** The newest events of the places and devices named, live (topic `events`; the server says what may be seen). */
function Events({ devices, locations }: { devices: readonly string[]; locations: readonly string[] }) {
  const t = useT('app');
  const { culture } = useCulture();
  const title = useEventTitle();
  const filter = useMemo(
    () => ({
      ...(devices.length === 0 ? {} : { entities: devices }),
      ...(locations.length === 0 ? {} : { locationsSubtree: locations }),
    }),
    [devices, locations],
  );
  const { events, ready } = useLiveEvents(filter);
  const stale = useLiveStale();
  if (!ready || stale) {
    return <p role="status">{t('synoptics.loading')}</p>;
  }
  return events.length === 0 ? (
    <p className="text-wp-text-muted">{t('synoptics.noEvents')}</p>
  ) : (
    <ul>
      {events.slice(0, listed).map((event) => (
        <li key={event.id} className="truncate">
          {/* Of a device: its page; else the journal. */}
          <TabLink
            to={event.source === null || event.source.isServer ? '/events' : `/devices/${event.source.entityId}`}
            className="hover:underline"
          >
            <time dateTime={event.sourceTime ?? event.receivedTime}>
              {new Date(event.sourceTime ?? event.receivedTime).toLocaleTimeString(culture)}
            </time>{' '}
            {title(event)}
          </TabLink>
        </li>
      ))}
    </ul>
  );
}

/** The colours of the lines, in order; each line is also named beside its colour. */
const strokes = ['var(--wp-accent)', 'var(--wp-state-maintenance)', 'var(--wp-state-unknown)', 'var(--wp-text-muted)'];

/** The last day of several values on one scale; a gap stays a gap. */
function Chart(props: {
  title: string;
  series: readonly Series[];
  lines: readonly (Trend | undefined)[];
  range: Range | undefined;
}) {
  const { culture, dir } = useCulture();
  const stale = useLiveStale();
  const number = new Intl.NumberFormat(culture, { maximumFractionDigits: 2 });
  return (
    <section dir={dir} aria-label={props.title} className="flex h-full flex-col">
      <p className="flex justify-between text-wp-text-muted">
        <span>{props.title}</span>
        {props.range === undefined ? null : (
          <span dir="ltr">
            {number.format(props.range.min)} – {number.format(props.range.max)}
          </span>
        )}
      </p>
      {/* Without a connection there is nothing to draw: said, not left empty. */}
      {stale ? <StaleNote /> : null}
      <svg viewBox="0 0 100 100" preserveAspectRatio="none" className="min-h-0 flex-1" aria-hidden="true">
        {props.lines.map((line, i) =>
          (line ?? []).map((run) => {
            const points = run.map(([x, y]) => `${String(x * 100)},${String(98 - y * 96)}`);
            return (
              <polyline
                key={`${String(i)}-${points[0] ?? ''}`}
                // A value on its own is a short stroke, so that it is seen.
                points={points.length > 1 ? points.join(' ') : `${points[0] ?? ''} ${points[0] ?? ''}`}
                fill="none"
                stroke={strokes[i % strokes.length]}
                strokeWidth={2}
                strokeLinecap="round"
                vectorEffect="non-scaling-stroke"
              />
            );
          }),
        )}
      </svg>
      <ul className="flex flex-wrap gap-x-3">
        {props.series.map((line, i) => (
          <li key={`${line.device} ${line.property}`} className="flex items-center gap-1">
            <span aria-hidden="true" className="h-1 w-3" style={{ background: strokes[i % strokes.length] }} />
            {line.label}
          </li>
        ))}
      </ul>
    </section>
  );
}
