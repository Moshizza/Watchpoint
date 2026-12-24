import { formatDuration, useCulture } from '@watchpoint/i18n';
import { useId, useMemo, useState } from 'react';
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
  /** Display names. Devices are read from the registry when absent; an unknown name shows the id. */
  deviceName?: (deviceId: string) => string | undefined;
  userName?: (userId: string) => string | undefined;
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
export function CommandJournal({ canViewAll, deviceName: givenName, userName }: CommandJournalProps) {
  const { t, commandName } = useOperationText();
  const { culture } = useCulture();
  const textId = useId();
  const stateId = useId();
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
        deviceName(item.deviceId) ?? item.deviceId,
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
          <div role="radiogroup" aria-label={t('commands.journal.title')} className="flex gap-1">
            {(['mine', 'all'] as const).map((v) => (
              <button
                key={v}
                type="button"
                role="radio"
                aria-checked={view === v}
                data-testid={`journal-view-${v}`}
                onClick={() => setView(v)}
                className="px-2 py-1 text-sm rounded border border-wp-border cursor-pointer aria-checked:bg-wp-surface-raised"
              >
                {t(`commands.journal.${v}`)}
              </button>
            ))}
          </div>
        ) : null}
        <div className="flex flex-col gap-1">
          <label htmlFor={textId} className="text-xs">
            {t('commands.journal.filterText')}
          </label>
          <input
            id={textId}
            data-testid="journal-filter-text"
            value={text}
            onChange={(e) => setText(e.target.value)}
            className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
          />
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={stateId} className="text-xs">
            {t('commands.journal.filterState')}
          </label>
          <select
            id={stateId}
            data-testid="journal-filter-state"
            value={state}
            onChange={(e) => setState(e.target.value as CommandState | '')}
            className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
          >
            <option value="">{t('commands.journal.anyState')}</option>
            {states.map((s) => (
              <option key={s} value={s}>
                {t(`commands.status.${stateKeys[s]}`)}
              </option>
            ))}
          </select>
        </div>
      </div>
      {liveStale ? <StaleNote /> : null}
      <table className="text-sm w-full">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c} className="text-start font-medium">
                {t(`commands.journal.columns.${c}`)}
              </th>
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
                <td>{deviceName(item.deviceId) ?? item.deviceId}</td>
                <td>{commandName(item.command)}</td>
                <td>{summarizeArguments(item.arguments)}</td>
                <td>{userName?.(item.issuerUser) ?? item.issuerUser}</td>
                <td>
                  <CommandStatus item={item} />
                </td>
                <td>{item.reason ?? ''}</td>
                <td>{duration === undefined ? '' : formatDuration(duration, culture)}</td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {rows.length === 0 ? <p className="text-sm text-wp-text-muted">{t('commands.journal.empty')}</p> : null}
    </section>
  );
}
