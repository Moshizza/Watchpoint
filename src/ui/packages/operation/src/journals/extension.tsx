import { List, Terminal } from 'lucide-react';
import { useCulture } from '@watchpoint/i18n';
import type { OperationExtension } from '../app/extensions.ts';
import { CommandJournal } from '../commands/CommandJournal.tsx';
import { DeviceCommands } from '../commands/DeviceCommands.tsx';
import { EventJournal } from '../events/EventJournal.tsx';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDevice } from '../shared/queries.ts';

/** `/events` and the device page "Events" tab: the event journal, gated by the caller's permissions (UIO §11). */
export function EventsPage(props: { device?: string }) {
  const permissions = usePermissions();
  return (
    <EventJournal
      {...(props.device === undefined ? {} : { device: props.device })}
      canViewPersonalData={permissions.has(operationPermissions.personalDataView)}
      canExport={permissions.has(operationPermissions.eventsExport)}
      canAddNote={permissions.has(operationPermissions.notesCreate)}
    />
  );
}

/** `/commands`: the command journal; "all commands" with `commands.viewAll` (UIO §10.2). */
export function CommandsPage() {
  const permissions = usePermissions();
  return <CommandJournal canViewAll={permissions.has(operationPermissions.commandsViewAll)} />;
}

/** The device page "Commands" tab (UIO §6, §10.1). */
export function DeviceCommandsTab(props: { deviceId: string }) {
  const { culture } = useCulture();
  const device = useDevice(props.deviceId);
  const name = device.data === undefined ? props.deviceId : deviceTitle(device.data, culture);
  return <DeviceCommands deviceId={props.deviceId} deviceName={name} />;
}

/**
 * T2.15's part of the operation UI, plugged into the shell (T1.23 `OperationExtension`): routes `/events` and
 * `/commands`, device page tabs *Commands* and *Events*.
 */
export const journalsExtension: OperationExtension = {
  id: 'journals',
  routes: [
    { path: 'events', element: <EventsPage /> },
    { path: 'commands', element: <CommandsPage /> },
  ],
  journals: [
    {
      id: 'events',
      icon: List,
      labelKey: 'navigator.events',
      path: '/events',
      permitted: (codes) => codes.includes(operationPermissions.eventsView),
    },
    {
      id: 'commands',
      icon: Terminal,
      labelKey: 'navigator.commands',
      path: '/commands',
      // The caller's own commands need only the right to run one; all commands need `commands.viewAll`.
      permitted: (codes) => codes.some((code) => code.startsWith('commands.')),
    },
  ],
  tabTitle: (path, t) => {
    const page = /^\/(events|commands)(\/|\?|$)/.exec(path)?.[1];
    return page === undefined ? undefined : t(`navigator.${page}`);
  },
  deviceTabs: [
    { id: 'commands', labelKey: 'commands.title', render: ({ deviceId }) => <DeviceCommandsTab deviceId={deviceId} /> },
    { id: 'events', labelKey: 'eventJournal.tab', render: ({ deviceId }) => <EventsPage device={deviceId} /> },
  ],
};
