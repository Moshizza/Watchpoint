import { Button, IconButton, Message, PriorityBars, Table } from '@watchpoint/ui';
import { ExternalLink } from 'lucide-react';
import { useErrorText } from '../shared/errors.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useAlarms } from './AlarmsContext.tsx';
import { useFollowHistory } from './history.ts';
import { useDeviceAlarmHistory } from './hooks.ts';
import { pastTitle } from './model.ts';
import { useAlarmText } from './text.ts';

/**
 * The alarms of a device that closed in the last 30 days (UIO §6). `justClosed`: alarms that left the open list while the
 * page was open; the history is written a moment later, so it is read again until it has them.
 */
export function DeviceAlarmHistory({ deviceId, justClosed }: { deviceId: string; justClosed: readonly string[] }) {
  const { t, band, time, culture } = useAlarmText();
  const errorText = useErrorText();
  const { siteZone, open } = useAlarms();
  const history = useDeviceAlarmHistory(deviceId);
  const alarms = history.data?.pages.flatMap((page) => page.items);
  const limitedFrom = history.data?.pages[0]?.limitedFrom;
  const missing = alarms !== undefined && justClosed.some((id) => alarms.every((alarm) => alarm.id !== id));
  useFollowHistory(missing, justClosed.join(','), history.refetch);

  return (
    <section
      aria-label={t('alarms.history.title')}
      data-testid="device-alarm-history"
      className="mt-4 flex flex-col gap-2"
    >
      <h3 className="text-sm font-semibold">{t('alarms.history.title')}</h3>
      {history.outdated ? <StaleNote /> : null}
      {limitedFrom === undefined ? null : (
        <p role="note" className="text-sm text-wp-text-muted">
          {t('alarms.history.limited', { date: time(limitedFrom, siteZone) })}
        </p>
      )}
      {history.error === null ? null : <Message tone="error">{errorText(history.error).title}</Message>}
      {history.isPending ? (
        <p role="status" className="text-sm text-wp-text-muted">
          {t('alarms.loading')}
        </p>
      ) : null}
      {alarms === undefined ? null : alarms.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('alarms.history.empty')}</p>
      ) : (
        <Table dense>
          <thead>
            <tr>
              <th>{t('alarms.columns.priority')}</th>
              <th>{t('alarms.columns.time')}</th>
              <th>{t('alarms.columns.title')}</th>
              <th>{t('alarms.history.closed')}</th>
              <th className="text-end">{t('alarms.columns.count')}</th>
              <th className="text-end">{t('alarms.columns.actions')}</th>
            </tr>
          </thead>
          <tbody>
            {alarms.map((alarm) => (
              <tr
                key={alarm.id}
                data-testid="past-alarm-row"
                data-alarm={alarm.id}
                onDoubleClick={() => open(alarm.id, alarm.raisedAt)}
              >
                <td>
                  <span className="flex items-center gap-1">
                    <PriorityBars band={alarm.band} />
                    {band(alarm.band)}
                  </span>
                </td>
                <td>{time(alarm.raisedAt, siteZone)}</td>
                <td>{pastTitle(alarm, culture)}</td>
                <td>{time(alarm.closedAt, siteZone)}</td>
                <td className="text-end">{alarm.count > 1 ? t('alarms.count', { count: alarm.count }) : ''}</td>
                <td className="text-end">
                  <IconButton
                    label={t('alarms.actions.open')}
                    variant="quiet"
                    size="sm"
                    data-testid="past-alarm-open"
                    onClick={() => open(alarm.id, alarm.raisedAt)}
                  >
                    <ExternalLink className="rtl:-scale-x-100" aria-hidden="true" />
                  </IconButton>
                </td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
      {history.hasNextPage ? (
        <Button
          data-testid="past-alarms-more"
          disabled={history.isFetchingNextPage}
          onClick={() => void history.fetchNextPage()}
          className="self-center"
        >
          {t('alarms.history.loadMore')}
        </Button>
      ) : null}
    </section>
  );
}
