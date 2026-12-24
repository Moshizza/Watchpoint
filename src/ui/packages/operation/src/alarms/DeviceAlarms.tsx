import { useMemo, useState } from 'react';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { useAcknowledge } from './actions.ts';
import { AlarmRow } from './AlarmRow.tsx';
import { useAlarms } from './AlarmsContext.tsx';
import { compareAlarms } from './model.ts';
import { useAlarmText } from './text.ts';

/** The device page *Alarms* tab (UIO §6): the device's open alarms, in the console order. */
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
  if (alarms.length === 0) {
    return (
      <>
        {liveStale ? <StaleNote /> : null}
        <p role="status" className="text-sm text-wp-text-muted">
          {live.ready ? t('alarms.empty') : t('alarms.loading')}
        </p>
      </>
    );
  }
  return (
    <>
      {liveStale ? <StaleNote /> : null}
      <div role="grid" aria-label={t('alarms.list')} data-testid="device-alarms" className="flex flex-col">
        {alarms.map((alarm, index) => (
          <div key={alarm.id} style={{ height: 36 }}>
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
    </>
  );
}
