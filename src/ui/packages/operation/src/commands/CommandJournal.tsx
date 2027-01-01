import { formatDuration, useCulture } from '@watchpoint/i18n';
import { Field, Segmented, Select, Table, TextInput } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { CommandStatus } from './CommandStatus.tsx';
import { useLiveCommands } from './hooks.ts';
import { summarizeArguments, type CommandItem, type CommandState } from './model.ts';
import { useMyCommands } from './MyCommands.tsx';
import { useOperationText } from './text.ts';
import { useDeviceNames } from '../shared/queries.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';

const states: readonly CommandState[] = [
  'awaitingApproval',
  'queued',
  'dispatched',
  'succeeded',
  'verified',
  'failed',
  'timedOut',
  'rejected',
  'unverified',
  'expired',
  'cancelled',
];

const stateKeys: Record<CommandState, string> = {
  requested: 'sending',
  awaitingApproval: 'waitingApproval',
  queued: 'queued',
  dispatched: 'sent',
  succeeded: 'succeeded',
  verified: 'verified',
  failed: 'failed',
  timedOut: 'timedOut',
  rejected: 'rejected',
  unverified: 'unverified',
  expired: 'expired',
  cancelled: 'cancelled',
};

export interface CommandJournalProps {
  /** The caller holds `commands.viewAll` (supervisors see all commands, UIO §10.2). */
  canViewAll: boolean;
  /** Display names of devices; read from the registry when absent. */
  deviceName?: (deviceId: string) => string | undefined;
}

/** `PT…S` between request and completion (ISO 8601 for `formatDuration`). */
function durationOf(item: CommandItem): string | undefined {
  const end = item.verifiedAt ?? item.completedAt;
  if (end === null) {
    return undefined;
  }
  const seconds = Math.max(0, Math.round((Date.parse(end) - Date.parse(item.requestedAt)) / 1000));
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  const s = seconds % 60;
  return `PT${h > 0 ? `${h}H` : ''}${m > 0 ? `${m}M` : ''}${s}S`;
}

/**
 * The command journal panel (UIO §10.2): the caller's commands live, or all commands with `commands.viewAll`; filters
 * on text and status. Columns: time, device, command, arguments, issuer, status, reason, duration.
 */
export function CommandJournal({ canViewAll, deviceName: givenName }: CommandJournalProps) {
  const { t, commandName } = useOperationText();
  const { culture } = useCulture();
  const [view, setView] = useState<'mine' | 'all'>('mine');
  const [text, setText] = useState('');
  const [state, setState] = useState<CommandState | ''>('');
  const mine = useMyCommands();
  const liveStale = useLiveStale();
  const all = useLiveCommands(view === 'all' && canViewAll ? { all: true } : undefined);
  const source = view === 'all' && canViewAll ? all.items : mine.items;
  const readName = useDeviceNames(givenName === undefined ? source.map((item) => item.deviceId) : []);
  const deviceName = givenName ?? readName;

  const rows = useMemo(() => {
    const needle = text.trim().toLocaleLowerCase(culture);
    return source.filter((item) => {
      if (state !== '' && item.state !== state) {
        return false;
      }
      if (needle === '') {
        return true;
      }
      const haystack = [
        commandName(item.command),
        item.command,
        deviceName(item.deviceId) ?? '',
        item.issuerUserName ?? '',
        item.reason ?? '',
        summarizeArguments(item.arguments),
      ]
        .join(' ')
        .toLocaleLowerCase(culture);
      return haystack.includes(needle);
    });
  }, [source, text, state, culture, commandName, deviceName]);

  const columns = ['time', 'device', 'command', 'arguments', 'issuer', 'status', 'reason', 'duration'] as const;
  return (
    <section aria-label={t('commands.journal.title')} data-testid="command-journal" className="flex flex-col gap-2">
      <div className="flex flex-wrap items-end gap-3">
        {canViewAll ? (
          <Segmented
            label={t('commands.journal.title')}
            value={view}
            onChange={setView}
            options={(['mine', 'all'] as const).map((v) => ({ value: v, label: t(`commands.journal.${v}`) }))}
          />
        ) : null}
        <Field label={t('commands.journal.filterText')}>
          <TextInput data-testid="journal-filter-text" value={text} onChange={(e) => setText(e.target.value)} />
        </Field>
        <Field label={t('commands.journal.filterState')}>
          <Select
            data-testid="journal-filter-state"
            value={state}
            onChange={(e) => setState(e.target.value as CommandState | '')}
          >
            <option value="">{t('commands.journal.anyState')}</option>
            {states.map((s) => (
              <option key={s} value={s}>
                {t(`commands.status.${stateKeys[s]}`)}
              </option>
            ))}
          </Select>
        </Field>
      </div>
      {liveStale ? <StaleNote /> : null}
      <Table dense>
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c}>{t(`commands.journal.columns.${c}`)}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((item) => {
            const duration = durationOf(item);
            return (
              <tr key={item.id} data-testid="journal-row" data-command={item.id}>
                <td>
                  <time dateTime={item.requestedAt}>{new Date(item.requestedAt).toLocaleTimeString(culture)}</time>
                </td>
                <td>{deviceName(item.deviceId) ?? t('commands.journal.unknownDevice')}</td>
                <td>{commandName(item.command)}</td>
                <td>{summarizeArguments(item.arguments)}</td>
                <td>{item.issuerUserName ?? t('commands.journal.unknownUser')}</td>
                <td>
                  <CommandStatus item={item} />
                </td>
                <td>{item.reason ?? ''}</td>
                <td>{duration === undefined ? '' : formatDuration(duration, culture)}</td>
              </tr>
            );
          })}
        </tbody>
      </Table>
      {rows.length === 0 ? <p className="text-sm text-wp-text-muted">{t('commands.journal.empty')}</p> : null}
    </section>
  );
}
