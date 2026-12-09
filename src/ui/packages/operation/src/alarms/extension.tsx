import type { OperationExtension } from '../app/extensions.ts';
import { AlarmConsole } from './AlarmConsole.tsx';
import { AlarmDetails } from './AlarmDetails.tsx';
import { AlarmsProvider, useAlarms } from './AlarmsContext.tsx';
import { DeviceAlarms } from './DeviceAlarms.tsx';

/** The alarm workspace of the bottom panel: the console, and the open alarm's details beside it (UIO §7–§8). */
export function AlarmWorkspace() {
  const { openId, close } = useAlarms();
  return (
    <div className="flex h-full min-h-[240px] gap-2">
      <div className="min-w-0 flex-1">
        <AlarmConsole />
      </div>
      {openId === undefined ? null : (
        <aside className="w-[28rem] max-w-[50%] shrink-0 overflow-auto border-s border-wp-border ps-2">
          <AlarmDetails key={openId} id={openId} onClose={close} />
        </aside>
      )}
    </div>
  );
}

/**
 * T2.14's part of the operation UI (T1.23 `OperationExtension`): one `alarms` subscription for the whole signed-in
 * shell, the alarm console in the bottom panel, the device page *Alarms* tab.
 */
export const alarmsExtension: OperationExtension = {
  id: 'alarms',
  provider: (children) => <AlarmsProvider>{children}</AlarmsProvider>,
  bottomPanel: <AlarmWorkspace />,
  deviceTabs: [
    { id: 'alarms', labelKey: 'alarms.tab', render: ({ deviceId }) => <DeviceAlarms deviceId={deviceId} /> },
  ],
};
