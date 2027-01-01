import { Button, Checkbox, cn, IconButton, PriorityBars } from '@watchpoint/ui';
import { Check, ChevronRight, CircleDot } from 'lucide-react';
import { memo } from 'react';
import { dragsDevice } from '../shared/dragDevice.ts';
import { useAlarms, useAlarmSource } from './AlarmsContext.tsx';
import { isUnacknowledged, type AlarmItem } from './model.ts';
import { useAlarmText } from './text.ts';

/** An alarm that waits for somebody has the colour of its priority on the whole row; a band the site has made itself is neutral. */
const waiting: Record<string, string> = {
  critical: 'border-wp-prio-critical bg-wp-prio-critical-bg',
  high: 'border-wp-prio-high bg-wp-prio-high-bg',
  medium: 'border-wp-prio-medium bg-wp-prio-medium-bg',
  low: 'border-wp-prio-low bg-wp-prio-low-bg',
  info: 'border-wp-prio-info bg-wp-prio-info-bg',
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

/** The parts of a row; the head of the list has the same. */
export const parts = {
  row: 'flex h-full items-center gap-3 px-3',
  what: 'flex min-w-0 flex-1 items-center gap-3',
  when: 'flex w-40 shrink-0 flex-col',
  who: 'flex w-36 shrink-0 flex-col @max-2xl:hidden',
  count: 'w-10 shrink-0 text-end @max-3xl:hidden',
  actions: 'flex w-41 shrink-0 items-center justify-end gap-1 @max-xl:w-19',
};

/** One alarm of the console (UIO §7 row): title with source and location, priority with time, state with owner, count, actions. */
export const AlarmRow = memo(function AlarmRow(props: AlarmRowProps) {
  const { alarm, index, focused, selected } = props;
  const { t, title, band, state, time } = useAlarmText();
  const { siteZone, userZone } = useAlarms();
  const source = useAlarmSource(alarm.device);
  const text = title(alarm);
  const otherZone = siteZone !== undefined && siteZone !== userZone;
  const waits = isUnacknowledged(alarm);
  const StateIcon = waits ? CircleDot : Check;
  // On the ground of a priority only the full text colour can be read.
  const quiet = waits ? '' : 'text-wp-text-muted';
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
      className={cn(
        parts.row,
        'rounded border text-sm',
        waits ? (waiting[alarm.band] ?? 'border-wp-control bg-wp-surface-raised') : 'border-transparent bg-wp-surface',
        focused && 'outline-2 -outline-offset-2 outline-wp-accent',
      )}
    >
      <div className={parts.what}>
        <span role="gridcell" className="flex items-center">
          <Checkbox
            aria-label={t('alarms.select', { title: text })}
            checked={selected}
            onChange={(e) => props.onSelect(alarm.id, e.target.checked)}
          />
        </span>
        <PriorityBars band={alarm.band} />
        <div className="flex min-w-0 flex-col">
          <span role="gridcell" className={cn('truncate', waits && 'font-bold')} data-testid="alarm-title">
            {text}
          </span>
          <div className={cn('flex min-w-0 gap-1.5 text-xs', quiet)}>
            <span role="gridcell" className="shrink-0" data-testid="alarm-source">
              {source.name}
            </span>
            <span role="gridcell" className="min-w-0 truncate">
              {source.path.join(' › ')}
            </span>
          </div>
        </div>
      </div>
      <div className={parts.when}>
        <span role="gridcell" className="truncate font-semibold" data-testid="alarm-band">
          {band(alarm.band)}
        </span>
        <span role="gridcell" className={cn('truncate text-xs', quiet)} data-testid="alarm-time">
          {time(alarm.raisedAt, siteZone)}
          {otherZone ? (
            <abbr
              data-testid="alarm-site-zone"
              title={t('alarms.siteTime', { zone: siteZone })}
              className="ms-1 no-underline"
            >
              ⌖
            </abbr>
          ) : null}
        </span>
      </div>
      {props.site === undefined ? null : (
        <span role="gridcell" className="w-24 truncate" data-testid="alarm-site">
          {props.site}
        </span>
      )}
      <div className={parts.who}>
        <span role="gridcell" className="flex min-w-0 items-center gap-1.5 font-semibold">
          <StateIcon className="size-4 shrink-0" aria-hidden="true" />
          <span className="truncate" data-testid="alarm-state">
            {state(alarm.state)}
          </span>
        </span>
        <span role="gridcell" className={cn('truncate ps-5.5 text-xs', quiet)}>
          <Owner alarm={alarm} />
        </span>
      </div>
      <span role="gridcell" className={parts.count} data-testid="alarm-count">
        {alarm.count > 1 ? t('alarms.count', { count: alarm.count }) : ''}
      </span>
      <span role="gridcell" className={parts.actions}>
        {waits ? (
          <Button
            size="sm"
            variant="primary"
            aria-label={t('alarms.actions.acknowledge')}
            title={t(alarm.mayAcknowledge ? 'alarms.actions.acknowledge' : 'alarms.refused.acknowledge')}
            disabled={!alarm.mayAcknowledge}
            data-testid="alarm-ack"
            icon={<Check aria-hidden="true" className="@xl:hidden" />}
            onClick={(e) => {
              e.stopPropagation();
              // The button goes when the alarm is accepted; the focus stays in its row.
              e.currentTarget.closest<HTMLElement>('[role=row]')?.focus();
              props.onAcknowledge(alarm.id);
            }}
          >
            <span className="@max-xl:hidden">{t('alarms.actions.acknowledge')}</span>
          </Button>
        ) : null}
        <IconButton
          label={t('alarms.actions.open')}
          size="sm"
          variant="quiet"
          className="text-wp-text"
          data-testid="alarm-open"
          onClick={(e) => {
            e.stopPropagation();
            props.onOpen(alarm.id);
          }}
        >
          <ChevronRight aria-hidden="true" className="rtl:rotate-180" />
        </IconButton>
      </span>
    </div>
  );
});
