import { ErrorView } from '@watchpoint/ui';
import { StaleNote } from '../shared/StaleNote.tsx';
import { CommandButton } from './CommandButton.tsx';
import { useAvailableCommands } from './hooks.ts';
import { useOperationText } from './text.ts';

export interface DeviceCommandsProps {
  deviceId: string;
  deviceName: string;
}

/**
 * The command buttons of a device (device page "Commands" tab, UIO §6/§10.1): only the commands the server confirms
 * the caller may run, with their effective risk.
 */
export function DeviceCommands({ deviceId, deviceName }: DeviceCommandsProps) {
  const { t, errorText } = useOperationText();
  const query = useAvailableCommands(deviceId);
  if (query.error !== null) {
    return (
      <ErrorView message={errorText(query.error)} {...(query.error.traceId ? { traceId: query.error.traceId } : {})} />
    );
  }
  if (query.data === undefined) {
    return <p className="text-sm text-wp-text-muted">{t('datagrid.loading')}</p>;
  }
  if (query.data.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('commands.none')}</p>;
  }
  return (
    <section
      aria-label={t('commands.title')}
      className="flex flex-wrap items-start gap-3"
      data-testid="device-commands"
    >
      {query.outdated ? <StaleNote /> : null}
      {query.data.map((available) => (
        <CommandButton key={available.command} deviceId={deviceId} deviceName={deviceName} available={available} />
      ))}
    </section>
  );
}
