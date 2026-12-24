import { DateTimeInput } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { useOperationText } from '../commands/text.ts';
import { useErrorText } from '../shared/errors.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { EventFilters } from './EventFilters.tsx';
import { EventRow } from './EventRow.tsx';
import { ExportButton, NoteForm } from './EventTools.tsx';
import { useEventHistory, useLiveEvents } from './hooks.ts';
import { historyQuery, liveFilter, type EventFilters as Filters, type JournalEventDto } from './model.ts';

export interface EventJournalProps {
  /** Embedded in the device page: the journal of this device only (UIO §6, §11). */
  device?: string;
  /** `operate.personalData.view`: offers the person reference filter (masking itself is the server's). */
  canViewPersonalData?: boolean;
  /** `operate.events.export`. */
  canExport?: boolean;
  /** `operate.notes.create`. */
  canAddNote?: boolean;
  /** Clock (tests). */
  now?: () => Date;
}

const columns = ['time', 'severity', 'device', 'title', 'location', 'details'] as const;
const day = 24 * 60 * 60 * 1000;

/**
 * The event journal (route `/events`, device page tab; UIO §11): live mode from the `events` topic with pause, or
 * history mode over a time range with cursor paging; filters, export and operator notes.
 */
export function EventJournal({
  device,
  canViewPersonalData = false,
  canExport = false,
  canAddNote = false,
  now = () => new Date(),
}: EventJournalProps) {
  const { t } = useOperationText();
  const errorText = useErrorText();
  const [mode, setMode] = useState<'live' | 'history'>('live');
  const [filters, setFilters] = useState<Filters>({});
  const [range, setRange] = useState(() => {
    const to = now();
    return { from: new Date(to.getTime() - day), to };
  });
  const [applied, setApplied] = useState<Record<string, string> | undefined>();

  const effective = useMemo<Filters>(
    () => (device === undefined ? filters : { ...filters, entity: [device] }),
    [device, filters],
  );
  const live = useLiveEvents(mode === 'live' ? liveFilter(effective) : undefined);
  const liveStale = useLiveStale();
  const history = useEventHistory(mode === 'history' ? applied : undefined);

  const apply = () => setApplied(historyQuery(effective, range.from.toISOString(), range.to.toISOString()));
  const switchTo = (next: 'live' | 'history') => {
    setMode(next);
    if (next === 'history' && applied === undefined) {
      apply();
    }
  };

  const rows: JournalEventDto[] = mode === 'live' ? live.events : (history.data?.pages.flatMap((p) => p.items) ?? []);
  const exportQuery = {
    from: range.from.toISOString(),
    to: range.to.toISOString(),
    ...(effective.category === undefined ? {} : { category: effective.category }),
    ...(effective.kind === undefined ? {} : { kind: effective.kind }),
    ...(effective.minSeverity === undefined ? {} : { minSeverity: effective.minSeverity }),
    ...(effective.text === undefined ? {} : { text: effective.text }),
    alarms: false,
    commands: false,
  };

  return (
    <section aria-label={t('eventJournal.title')} data-testid="event-journal" className="flex flex-col gap-3">
      <div className="flex flex-wrap items-center gap-2">
        <div role="radiogroup" aria-label={t('eventJournal.title')} className="flex gap-1">
          {(['live', 'history'] as const).map((m) => (
            <button
              key={m}
              type="button"
              role="radio"
              aria-checked={mode === m}
              data-testid={`event-mode-${m}`}
              onClick={() => switchTo(m)}
              className="px-2 py-1 text-sm rounded border border-wp-border cursor-pointer aria-checked:bg-wp-surface-raised"
            >
              {t(`eventJournal.${m}`)}
            </button>
          ))}
        </div>
        {mode === 'live' ? (
          <>
            <button
              type="button"
              data-testid="event-pause"
              aria-pressed={live.paused}
              onClick={live.paused ? live.resume : live.pause}
              className="px-2 py-1 text-sm rounded border border-wp-border cursor-pointer"
            >
              {live.paused ? t('eventJournal.resume') : t('eventJournal.pause')}
            </button>
            {live.paused && live.newCount > 0 ? (
              <span role="status" data-testid="event-new-count" className="text-xs font-medium">
                {t('eventJournal.newEvents', { count: live.newCount })}
              </span>
            ) : null}
          </>
        ) : (
          <div className="flex flex-wrap items-end gap-2" data-testid="event-range">
            <span className="text-xs">{t('eventJournal.from')}</span>
            <DateTimeInput value={range.from} onChange={(from) => setRange({ ...range, from })} />
            <span className="text-xs">{t('eventJournal.to')}</span>
            <DateTimeInput value={range.to} onChange={(to) => setRange({ ...range, to })} />
            <button
              type="button"
              data-testid="event-apply"
              onClick={apply}
              className="px-2 py-1 text-sm rounded bg-wp-state-normal text-white cursor-pointer"
            >
              {t('eventJournal.apply')}
            </button>
          </div>
        )}
        {canExport && mode === 'history' ? <ExportButton query={exportQuery} /> : null}
        {canAddNote ? <NoteForm {...(device === undefined ? {} : { device })} /> : null}
      </div>

      <EventFilters
        value={filters}
        onChange={setFilters}
        live={mode === 'live'}
        canFilterPersons={canViewPersonalData}
        fixedEntity={device !== undefined}
      />

      {(mode === 'live' ? liveStale : history.outdated) ? <StaleNote /> : null}
      {history.error && mode === 'history' ? (
        <p role="alert" className="text-sm text-wp-state-alarm">
          {errorText(history.error).title}
        </p>
      ) : null}

      <table className="text-sm w-full">
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c} className="text-start font-medium">
                {t(`eventJournal.columns.${c}`)}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {rows.map((event) => (
            <EventRow key={event.id} event={event} />
          ))}
        </tbody>
      </table>
      {rows.length === 0 && (mode === 'live' || history.data !== undefined) ? (
        <p className="text-sm text-wp-text-muted">{t('eventJournal.empty')}</p>
      ) : null}
      {mode === 'history' && history.hasNextPage ? (
        <button
          type="button"
          data-testid="event-load-more"
          disabled={history.isFetchingNextPage}
          onClick={() => void history.fetchNextPage()}
          className="self-center px-3 py-1 text-sm rounded border border-wp-border cursor-pointer"
        >
          {t('eventJournal.loadMore')}
        </button>
      ) : null}
    </section>
  );
}
