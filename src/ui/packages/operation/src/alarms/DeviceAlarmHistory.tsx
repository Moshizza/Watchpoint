import { ExternalLink } from 'lucide-react';
import { useErrorText } from '../shared/errors.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { bandColours } from './AlarmRow.tsx';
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
      {history.error === null ? null : (
        <p role="alert" className="text-sm text-wp-state-alarm">
          {errorText(history.error).title}
        </p>
      )}
      {history.isPending ? (
        <p role="status" className="text-sm text-wp-text-muted">
          {t('alarms.loading')}
        </p>
      ) : null}
      {alarms === undefined ? null : alarms.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('alarms.history.empty')}</p>
      ) : (
        <table className="w-full text-sm">
          <thead>
            <tr className="text-xs text-wp-text-muted">
              <th className="text-start font-medium">{t('alarms.columns.priority')}</th>
              <th className="text-start font-medium">{t('alarms.columns.time')}</th>
              <th className="text-start font-medium">{t('alarms.columns.title')}</th>
              <th className="text-start font-medium">{t('alarms.history.closed')}</th>
              <th className="text-end font-medium">{t('alarms.columns.count')}</th>
              <th className="text-end font-medium">{t('alarms.columns.actions')}</th>
            </tr>
          </thead>
          <tbody>
            {alarms.map((alarm) => (
              <tr
                key={alarm.id}
                data-testid="past-alarm-row"
                data-alarm={alarm.id}
                className="border-b border-wp-border"
                onDoubleClick={() => open(alarm.id, alarm.raisedAt)}
              >
                <td>
                  <span className="flex items-center gap-1">
                    <span aria-hidden="true" className={`h-4 w-1.5 ${bandColours[alarm.band] ?? 'bg-slate-300'}`} />
                    {band(alarm.band)}
                  </span>
                </td>
                <td>{time(alarm.raisedAt, siteZone)}</td>
                <td>{pastTitle(alarm, culture)}</td>
                <td>{time(alarm.closedAt, siteZone)}</td>
                <td className="text-end">{alarm.count > 1 ? t('alarms.count', { count: alarm.count }) : ''}</td>
                <td className="text-end">
                  <button
                    type="button"
                    aria-label={t('alarms.actions.open')}
                    title={t('alarms.actions.open')}
                    data-testid="past-alarm-open"
                    className="rounded p-1 hover:bg-wp-surface-raised"
                    onClick={() => open(alarm.id, alarm.raisedAt)}
                  >
                    <ExternalLink className="h-4 w-4 rtl:-scale-x-100" aria-hidden="true" />
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {history.hasNextPage ? (
        <button
          type="button"
          data-testid="past-alarms-more"
          disabled={history.isFetchingNextPage}
          onClick={() => void history.fetchNextPage()}
          className="self-center rounded border border-wp-border px-3 py-1 text-sm"
        >
          {t('alarms.history.loadMore')}
        </button>
      ) : null}
    </section>
  );
}
