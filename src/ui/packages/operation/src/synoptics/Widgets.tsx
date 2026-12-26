import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import type { AggregateCounts } from '@watchpoint/live';
import { StateBadge } from '@watchpoint/ui';
import { useEffect, useMemo, useState } from 'react';

import { useAlarms } from '../alarms/AlarmsContext.tsx';
import { compareAlarms } from '../alarms/model.ts';
import { useAlarmText } from '../alarms/text.ts';
import { useOperation } from '../app/context.tsx';
import { useLiveEvents } from '../events/hooks.ts';
import { useEventTitle } from '../events/EventRow.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { toBadgeState } from '../shared/states.ts';
import type { DrawItem } from './drawList.ts';
import type { View } from './stage.ts';
import { mayShow, type Widget } from './widgets.ts';

/** The most alarms one list shows. */
const listed = 20;

/** The widgets of a plan, each over its box, moving and scaling with the drawing. */
export function Widgets(props: {
  items: readonly DrawItem[];
  view: View | undefined;
  counts: ReadonlyMap<string, AggregateCounts>;
}) {
  const view = props.view;
  if (view === undefined) {
    return null;
  }
  return (
    <div className="pointer-events-none absolute inset-0 overflow-hidden" dir="ltr">
      {props.items.map((item) => {
        const [frame] = item.shapes;
        return item.widget === undefined || frame?.draw !== 'rect' ? null : (
          <div
            key={item.id}
            className="pointer-events-auto absolute origin-top-left overflow-auto p-1 text-sm"
            style={{
              left: view.x + item.placement.x * view.scale,
              top: view.y + item.placement.y * view.scale,
              width: frame.w,
              height: frame.h,
              transform: `scale(${String(view.scale * item.placement.scale)})`,
            }}
          >
            <One widget={item.widget} label={item.label} counts={props.counts} />
          </div>
        );
      })}
    </div>
  );
}

function One(props: { widget: Widget; label: string; counts: ReadonlyMap<string, AggregateCounts> }) {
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
  const { live } = useAlarms();
  const { title } = useAlarmText();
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
  return alarms.length === 0 ? (
    <p className="text-wp-text-muted">{t('alarms.empty')}</p>
  ) : (
    <ul>
      {alarms.map((alarm) => (
        <li key={alarm.id} className="truncate">
          {title(alarm)}
        </li>
      ))}
    </ul>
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
          <time dateTime={event.sourceTime ?? event.receivedTime}>
            {new Date(event.sourceTime ?? event.receivedTime).toLocaleTimeString(culture)}
          </time>{' '}
          {title(event)}
        </li>
      ))}
    </ul>
  );
}
