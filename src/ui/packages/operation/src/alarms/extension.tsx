import { IconButton } from '@watchpoint/ui';
import { ExternalLink } from 'lucide-react';
import { useParams } from 'react-router';
import { useOperation } from '../app/context.tsx';
import type { OperationExtension } from '../app/extensions.ts';
import { AlarmConsole } from './AlarmConsole.tsx';
import { AlarmDetails } from './AlarmDetails.tsx';
import { AlarmPopups } from './AlarmPopups.tsx';
import { AlarmsProvider, useAlarms } from './AlarmsContext.tsx';
import { AlarmNotifyButton, AlarmSoundStrip, AlarmSoundTopBar } from './AlarmSoundControls.tsx';
import { DeviceAlarms } from './DeviceAlarms.tsx';
import { useAlarmText } from './text.ts';

/** The alarm workspace of the bottom panel: the console, and the open alarm's details beside it (UIO §7–§8). */
export function AlarmWorkspace(props: { undocked?: boolean }) {
  const { openId, openRaisedAt, close } = useAlarms();
  const { platform } = useOperation();
  const { t } = useAlarmText();
  const openWindow = props.undocked === true ? undefined : platform.openInNewWindow;
  return (
    <div className="flex h-full min-h-0 gap-3">
      <div className="min-h-0 min-w-0 flex-1">
        <AlarmConsole
          actions={
            openWindow === undefined ? null : (
              <IconButton
                label={t('alarms.actions.undock')}
                size="sm"
                data-testid="alarm-undock"
                onClick={() => openWindow('/alarms')}
              >
                <ExternalLink aria-hidden="true" className="rtl:-scale-x-100" />
              </IconButton>
            )
          }
        />
      </div>
      {openId === undefined ? null : (
        <aside className="w-[28rem] max-w-[50%] shrink-0 overflow-auto border-s border-wp-border ps-3">
          <AlarmDetails key={openId} id={openId} raisedAt={openRaisedAt} onClose={close} />
        </aside>
      )}
    </div>
  );
}

/** `/alarms`: the console on its own, e.g. in an undocked desktop window (UIO §7). */
function AlarmsPage() {
  return (
    <div className="h-full p-2" data-testid="alarms-page">
      <AlarmWorkspace undocked />
    </div>
  );
}

/** `/alarms/:id`: one alarm's details, e.g. from an OS notification (UIO §9). */
function AlarmPage() {
  const { id = '' } = useParams();
  return (
    <div className="h-full overflow-auto p-2" data-testid="alarm-page">
      <AlarmDetails key={id} id={id} />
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
  routes: [
    { path: 'alarms', element: <AlarmsPage /> },
    { path: 'alarms/:id', element: <AlarmPage /> },
  ],
  tabTitle: (path, t) => (/^\/alarms(\/|\?|$)/.test(path) ? t('alarms.tab') : undefined),
  bottomPanel: <AlarmWorkspace />,
  topBar: (
    <>
      <AlarmSoundTopBar />
      <AlarmNotifyButton />
    </>
  ),
  banner: <AlarmSoundStrip />,
  popups: { alarm: <AlarmPopups /> },
  deviceTabs: [
    { id: 'alarms', labelKey: 'alarms.tab', render: ({ deviceId }) => <DeviceAlarms deviceId={deviceId} /> },
  ],
};
