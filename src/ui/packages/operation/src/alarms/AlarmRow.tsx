import { Check, ExternalLink } from 'lucide-react';
import { memo } from 'react';
import { dragsDevice } from '../shared/dragDevice.ts';
import { useAlarms, useAlarmSource } from './AlarmsContext.tsx';
import { isUnacknowledged, type AlarmItem } from './model.ts';
import { useAlarmText } from './text.ts';

/** Colour stripe of each priority band (UIO §7); site bands outside the defaults use the neutral colour. */
export const bandColours: Record<string, string> = {
  critical: 'bg-red-600',
  high: 'bg-orange-500',
  medium: 'bg-amber-400',
  low: 'bg-sky-500',
  info: 'bg-slate-400',
};

export interface AlarmRowProps {
  alarm: AlarmItem;
  index: number;
  focused: boolean;
  selected: boolean;
  /** Federation: the site column (UIO-U-067); hidden on a single site. */
  site?: string;
  onSelect(id: string, selected: boolean): void;
  onAcknowledge(id: string): void;
  onOpen(id: string): void;
  onFocus(index: number): void;
}

function Owner({ alarm }: { alarm: AlarmItem }) {
  const { t } = useAlarmText();
  if (alarm.ownerUser !== null) {
    return <>{alarm.ownerUserName ?? t('alarms.unknownUser')}</>;
  }
  if (alarm.ownerGroup !== null) {
    return <>{alarm.ownerGroupName ?? t('alarms.unknownGroup')}</>;
  }
  return <>{t('alarms.noOwner')}</>;
}

/** One alarm of the console (UIO §7 row): band stripe, time, source, location, title, state, owner, count, actions. */
export const AlarmRow = memo(function AlarmRow(props: AlarmRowProps) {
  const { alarm, index, focused, selected } = props;
  const { t, title, band, state, time } = useAlarmText();
  const { siteZone, userZone } = useAlarms();
  const source = useAlarmSource(alarm.device);
  const text = title(alarm);
  const otherZone = siteZone !== undefined && siteZone !== userZone;
  return (
    <div
      role="row"
      aria-rowindex={index + 2}
      aria-selected={selected}
      data-testid="alarm-row"
      data-alarm={alarm.id}
      data-state={alarm.state}
      data-focused={focused ? 'true' : undefined}
      tabIndex={focused ? 0 : -1}
      {...dragsDevice(alarm.device)}
      onFocus={() => props.onFocus(index)}
      onDoubleClick={() => props.onOpen(alarm.id)}
      className={`flex items-center gap-2 border-b border-wp-border px-1 text-sm ${
        focused ? 'bg-wp-surface-raised outline outline-1 outline-wp-accent' : ''
      } ${isUnacknowledged(alarm) ? 'font-semibold' : ''}`}
      style={{ height: '100%' }}
    >
      <span role="gridcell" className="flex h-full items-center gap-1">
        <span aria-hidden="true" className={`h-full w-1.5 ${bandColours[alarm.band] ?? 'bg-slate-300'}`} />
        <input
          type="checkbox"
          aria-label={t('alarms.select', { title: text })}
          checked={selected}
          onChange={(e) => props.onSelect(alarm.id, e.target.checked)}
        />
        <span className="w-16 truncate" data-testid="alarm-band">
          {band(alarm.band)}
        </span>
      </span>
      <span role="gridcell" className="w-40 truncate" data-testid="alarm-time">
        {time(alarm.raisedAt, siteZone)}
        {otherZone ? (
          <abbr
            data-testid="alarm-site-zone"
            title={t('alarms.siteTime', { zone: siteZone })}
            className="ms-1 text-xs text-wp-text-muted no-underline"
          >
            ⌖
          </abbr>
        ) : null}
      </span>
      {props.site === undefined ? null : (
        <span role="gridcell" className="w-24 truncate" data-testid="alarm-site">
          {props.site}
        </span>
      )}
      <span role="gridcell" className="w-40 truncate" data-testid="alarm-source">
        {source.name}
      </span>
      <span role="gridcell" className="w-48 truncate text-wp-text-muted">
        {source.path.join(' › ')}
      </span>
      <span role="gridcell" className="min-w-0 flex-1 truncate" data-testid="alarm-title">
        {text}
      </span>
      <span role="gridcell" className="w-32 truncate" data-testid="alarm-state">
        {state(alarm.state)}
      </span>
      <span role="gridcell" className="w-28 truncate">
        <Owner alarm={alarm} />
      </span>
      <span role="gridcell" className="w-12 text-end" data-testid="alarm-count">
        {alarm.count > 1 ? t('alarms.count', { count: alarm.count }) : ''}
      </span>
      <span role="gridcell" className="flex gap-1">
        {isUnacknowledged(alarm) ? (
          <button
            type="button"
            aria-label={t('alarms.actions.acknowledge')}
            title={t(alarm.mayAcknowledge ? 'alarms.actions.acknowledge' : 'alarms.refused.acknowledge')}
            disabled={!alarm.mayAcknowledge}
            data-testid="alarm-ack"
            className="rounded p-1 hover:bg-wp-surface-raised disabled:opacity-50 disabled:cursor-not-allowed"
            onClick={(e) => {
              e.stopPropagation();
              props.onAcknowledge(alarm.id);
            }}
          >
            <Check className="h-4 w-4" aria-hidden="true" />
          </button>
        ) : null}
        <button
          type="button"
          aria-label={t('alarms.actions.open')}
          title={t('alarms.actions.open')}
          data-testid="alarm-open"
          className="rounded p-1 hover:bg-wp-surface-raised"
          onClick={(e) => {
            e.stopPropagation();
            props.onOpen(alarm.id);
          }}
        >
          <ExternalLink className="h-4 w-4 rtl:-scale-x-100" aria-hidden="true" />
        </button>
      </span>
    </div>
  );
});
