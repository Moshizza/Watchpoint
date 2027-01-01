import { useMemo, useState } from 'react';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { useAcknowledge } from './actions.ts';
import { AlarmRow } from './AlarmRow.tsx';
import { useAlarms } from './AlarmsContext.tsx';
import { DeviceAlarmHistory } from './DeviceAlarmHistory.tsx';
import { compareAlarms } from './model.ts';
import { useAlarmText } from './text.ts';

/** The device page *Alarms* tab (UIO §6): the device's open alarms, in the console order, then its closed ones. */
export function DeviceAlarms({ deviceId }: { deviceId: string }) {
  const { t } = useAlarmText();
  const { live, open } = useAlarms();
  const liveStale = useLiveStale();
  const { acknowledge } = useAcknowledge();
  const [focus, setFocus] = useState(0);
  const alarms = useMemo(
    () => [...live.items.values()].filter((a) => a.device === deviceId).sort(compareAlarms),
    [live.items, deviceId],
  );
  const justClosed = useJustClosed(deviceId, live.ready ? alarms.map((alarm) => alarm.id).join(',') : undefined);
  return (
    <div data-testid="device-alarms">
      {liveStale ? <StaleNote /> : null}
      {alarms.length === 0 ? (
        <p role="status" className="text-sm text-wp-text-muted">
          {live.ready ? t('alarms.empty') : t('alarms.loading')}
        </p>
      ) : (
        <div role="grid" aria-label={t('alarms.list')} className="@container flex flex-col gap-1">
          {alarms.map((alarm, index) => (
            <div key={alarm.id} className="h-14">
              <AlarmRow
                alarm={alarm}
                index={index}
                focused={index === focus}
                selected={false}
                onSelect={() => undefined}
                onAcknowledge={(id) => void acknowledge(id)}
                onOpen={open}
                onFocus={setFocus}
              />
            </div>
          ))}
        </div>
      )}
      <DeviceAlarmHistory key={deviceId} deviceId={deviceId} justClosed={justClosed} />
    </div>
  );
}

const split = (ids: string) => (ids === '' ? [] : ids.split(','));

/** The alarms of the device that were open since the page shows it and are not any more. `open`: undefined while the list loads. */
function useJustClosed(deviceId: string, open: string | undefined): readonly string[] {
  const [seen, setSeen] = useState<{ deviceId: string; ids: readonly string[] }>({ deviceId, ids: [] });
  const known = seen.deviceId === deviceId ? seen.ids : [];
  const now = open === undefined ? [] : split(open);
  if (seen.deviceId !== deviceId || now.some((id) => !known.includes(id))) {
    // Adjusted during the render, before anything is shown.
    setSeen({ deviceId, ids: [...new Set([...known, ...now])] });
  }
  return useMemo(() => {
    if (open === undefined) {
      return [];
    }
    const current = new Set(split(open));
    return seen.ids.filter((id) => !current.has(id));
  }, [seen.ids, open]);
}
