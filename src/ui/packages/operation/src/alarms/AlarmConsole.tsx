import { observeElementRect, useVirtualizer, type Virtualizer } from '@tanstack/react-virtual';
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import { usePreferences } from '../shared/preferences.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { useAcknowledge } from './actions.ts';
import { AlarmRow } from './AlarmRow.tsx';
import { useAlarms } from './AlarmsContext.tsx';
import { useLiveAlarms } from './hooks.ts';
import {
  alarmLiveFilter,
  alarmStates,
  compareAlarms,
  countAlarms,
  defaultBands,
  matchesQuick,
  nextMostUrgent,
  type AlarmFilters,
  type AlarmItem,
  type AlarmPreset,
  type AlarmState,
  type QuickFilter,
} from './model.ts';
import { useAlarmText } from './text.ts';

const rowHeight = 36;
/** The list keeps a usable height where layout is not measured (tests, hidden panels). */
const fallbackRect = { width: 1024, height: 360 };

const observeWithFallback = (
  instance: Virtualizer<HTMLDivElement, Element>,
  callback: (rect: { width: number; height: number }) => void,
) => observeElementRect(instance, (rect) => callback(rect.height > 0 ? rect : fallbackRect));

const sameQuick = (a: QuickFilter | undefined, b: QuickFilter) =>
  a !== undefined && a.kind === b.kind && (a.kind !== 'band' || (b.kind === 'band' && a.band === b.band));

function Counters(props: {
  counts: ReturnType<typeof countAlarms>;
  quick: QuickFilter | undefined;
  onQuick(quick: QuickFilter | undefined): void;
}) {
  const { t, band } = useAlarmText();
  const { counts, quick } = props;
  const button = (key: string, label: string, value: number, filter: QuickFilter | undefined) => {
    const pressed = filter === undefined ? quick === undefined : sameQuick(quick, filter);
    return (
      <button
        key={key}
        type="button"
        aria-pressed={pressed}
        data-testid={`alarm-counter-${key}`}
        className={`rounded border px-2 py-0.5 text-xs ${pressed ? 'border-wp-primary bg-wp-surface-raised' : 'border-wp-border'}`}
        onClick={() => props.onQuick(pressed ? undefined : filter)}
      >
        {label} <span data-testid="alarm-counter-value">{value}</span>
      </button>
    );
  };
  return (
    <div role="toolbar" aria-label={t('alarms.counters.label')} className="flex flex-wrap items-center gap-1">
      {button('active', t('alarms.counters.active'), counts.active, undefined)}
      {button('unacknowledged', t('alarms.counters.unacknowledged'), counts.unacknowledged, { kind: 'unacknowledged' })}
      {button('mine', t('alarms.counters.mine'), counts.mine, { kind: 'mine' })}
      {defaultBands.map((b) =>
        button(`band-${b.name}`, band(b.name), counts.byBand[b.name] ?? 0, { kind: 'band', band: b.name }),
      )}
    </div>
  );
}

const numberOrUndefined = (value: string) => {
  const parsed = Number.parseInt(value, 10);
  return Number.isNaN(parsed) ? undefined : parsed;
};

function Filters(props: { value: AlarmFilters; onApply(filters: AlarmFilters): void }) {
  const { t, state } = useAlarmText();
  const prefs = usePreferences();
  const [draft, setDraft] = useState(props.value);
  const [presets, setPresets] = useState<AlarmPreset[]>(() => prefs.read<AlarmPreset[]>('alarms.presets', []));
  const [name, setName] = useState('');
  const savePresets = (next: AlarmPreset[]) => {
    setPresets(next);
    prefs.write('alarms.presets', next);
  };
  /** Sets members; `undefined` removes one (the filter only carries what is set). */
  const update = (patch: { [K in keyof AlarmFilters]?: AlarmFilters[K] | undefined }) => {
    const next: Record<string, unknown> = { ...draft };
    for (const [key, value] of Object.entries(patch)) {
      if (value === undefined) {
        Reflect.deleteProperty(next, key);
      } else {
        next[key] = value;
      }
    }
    setDraft(next as AlarmFilters);
  };
  return (
    <form
      aria-label={t('alarms.filters.label')}
      className="flex flex-wrap items-end gap-2 text-xs"
      onSubmit={(e) => {
        e.preventDefault();
        props.onApply(draft);
      }}
    >
      <label className="flex flex-col">
        {t('alarms.filters.minPriority')}
        <input
          type="number"
          min={1}
          max={1000}
          className="w-20 rounded border border-wp-border px-1"
          data-testid="alarm-filter-minPriority"
          value={draft.minPriority ?? ''}
          onChange={(e) => update({ minPriority: numberOrUndefined(e.target.value) })}
        />
      </label>
      <label className="flex flex-col">
        {t('alarms.filters.maxPriority')}
        <input
          type="number"
          min={1}
          max={1000}
          className="w-20 rounded border border-wp-border px-1"
          data-testid="alarm-filter-maxPriority"
          value={draft.maxPriority ?? ''}
          onChange={(e) => update({ maxPriority: numberOrUndefined(e.target.value) })}
        />
      </label>
      <label className="flex flex-col">
        {t('alarms.filters.state')}
        <select
          className="rounded border border-wp-border px-1"
          data-testid="alarm-filter-state"
          value={draft.states?.[0] ?? ''}
          onChange={(e) => update({ states: e.target.value === '' ? undefined : [e.target.value as AlarmState] })}
        >
          <option value="">{t('alarms.filters.anyState')}</option>
          {alarmStates
            .filter((s) => s !== 'closed')
            .map((s) => (
              <option key={s} value={s}>
                {state(s)}
              </option>
            ))}
        </select>
      </label>
      <label className="flex flex-col">
        {t('alarms.filters.location')}
        <input
          className="w-40 rounded border border-wp-border px-1"
          data-testid="alarm-filter-location"
          value={draft.locationsSubtree?.join(', ') ?? ''}
          onChange={(e) => {
            const ids = e.target.value
              .split(',')
              .map((v) => v.trim())
              .filter((v) => v !== '');
            update({ locationsSubtree: ids.length === 0 ? undefined : ids });
          }}
        />
      </label>
      <label className="flex flex-col">
        {t('alarms.filters.category')}
        <select
          className="rounded border border-wp-border px-1"
          data-testid="alarm-filter-category"
          value={draft.categories?.[0] ?? ''}
          onChange={(e) => update({ categories: e.target.value === '' ? undefined : [e.target.value] })}
        >
          <option value="">{t('alarms.filters.anyCategory')}</option>
          {['device', 'health', 'system', 'operator'].map((c) => (
            <option key={c} value={c}>
              {t(`eventJournal.category.${c}`)}
            </option>
          ))}
        </select>
      </label>
      <label className="flex items-center gap-1">
        <input
          type="checkbox"
          data-testid="alarm-filter-mine"
          checked={draft.mine === true}
          onChange={(e) => update({ mine: e.target.checked ? true : undefined })}
        />
        {t('alarms.filters.mine')}
      </label>
      <label className="flex items-center gap-1">
        <input
          type="checkbox"
          data-testid="alarm-filter-unassigned"
          checked={draft.unassigned === true}
          onChange={(e) => update({ unassigned: e.target.checked ? true : undefined })}
        />
        {t('alarms.filters.unassigned')}
      </label>
      <button type="submit" data-testid="alarm-filter-apply" className="rounded border border-wp-border px-2">
        {t('alarms.filters.apply')}
      </button>
      <button
        type="button"
        data-testid="alarm-filter-reset"
        className="rounded border border-wp-border px-2"
        onClick={() => {
          setDraft({});
          props.onApply({});
        }}
      >
        {t('alarms.filters.reset')}
      </button>
      <label className="flex flex-col">
        {t('alarms.presets.label')}
        <select
          className="rounded border border-wp-border px-1"
          data-testid="alarm-preset"
          value=""
          onChange={(e) => {
            const preset = presets.find((p) => p.name === e.target.value);
            if (preset !== undefined) {
              setDraft(preset.filters);
              props.onApply(preset.filters);
            }
          }}
        >
          <option value="">{t('alarms.presets.none')}</option>
          {presets.map((p) => (
            <option key={p.name} value={p.name}>
              {p.name}
            </option>
          ))}
        </select>
      </label>
      <input
        aria-label={t('alarms.presets.name')}
        placeholder={t('alarms.presets.name')}
        className="w-28 rounded border border-wp-border px-1"
        data-testid="alarm-preset-name"
        value={name}
        onChange={(e) => setName(e.target.value)}
      />
      <button
        type="button"
        data-testid="alarm-preset-save"
        className="rounded border border-wp-border px-2"
        disabled={name.trim() === ''}
        onClick={() => {
          savePresets([...presets.filter((p) => p.name !== name.trim()), { name: name.trim(), filters: draft }]);
          setName('');
        }}
      >
        {t('alarms.presets.save')}
      </button>
    </form>
  );
}

export interface AlarmConsoleProps {
  /** Federation: the site of each alarm; the column is hidden with a single site (UIO-U-067). */
  siteOf?: (alarm: AlarmItem) => string | undefined;
}

/**
 * The alarm console (UIO §7, bottom panel): counters bar, filters (sent to the `alarms` subscription), saved presets,
 * the virtualised list in the default order, acknowledge (row, selection, next most urgent with `A`), keyboard
 * navigation (↑/↓, Enter opens the details).
 */
export function AlarmConsole({ siteOf }: AlarmConsoleProps) {
  const { t } = useAlarmText();
  const { live: all, me, open } = useAlarms();
  const liveStale = useLiveStale();
  const [filters, setFilters] = useState<AlarmFilters>({});
  const subscription = alarmLiveFilter(filters);
  const filtered = Object.keys(subscription).length > 0;
  const own = useLiveAlarms(filtered ? subscription : undefined);
  const source = filtered ? own : all;
  const [quick, setQuick] = useState<QuickFilter>();
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [focus, setFocus] = useState(0);
  const { acknowledge, acknowledgeMany } = useAcknowledge();

  const sorted = useMemo(() => [...source.items.values()].sort(compareAlarms), [source.items]);
  const counts = useMemo(() => countAlarms(sorted, me), [sorted, me]);
  const visible = useMemo(() => sorted.filter((a) => matchesQuick(a, quick, me)), [sorted, quick, me]);
  const sites = useMemo(() => new Set(siteOf === undefined ? [] : visible.map(siteOf)), [visible, siteOf]);
  const showSite = siteOf !== undefined && sites.size > 1;

  useEffect(() => {
    // Selection follows the list: an alarm that left it is no longer selected.
    setSelected((previous) => {
      const next = new Set([...previous].filter((id) => source.items.has(id)));
      return next.size === previous.size ? previous : next;
    });
  }, [source.items]);
  const focusIndex = Math.min(focus, Math.max(visible.length - 1, 0));

  const scroller = useRef<HTMLDivElement>(null);
  const virtualizer = useVirtualizer({
    count: visible.length,
    getScrollElement: () => scroller.current,
    estimateSize: () => rowHeight,
    overscan: 8,
    initialRect: fallbackRect,
    observeElementRect: observeWithFallback,
  });

  const move = useCallback(
    (index: number) => {
      const next = Math.max(0, Math.min(index, visible.length - 1));
      setFocus(next);
      virtualizer.scrollToIndex(next);
    },
    [visible.length, virtualizer],
  );

  const next = useMemo(() => nextMostUrgent(visible.filter((alarm) => alarm.mayAcknowledge)), [visible]);
  // One is enough: the answer to a batch says which alarms were refused.
  const selectedAllowed = [...selected].some((id) => all.items.get(id)?.mayAcknowledge);
  const nextId = next?.id;
  const ackNext = useCallback(() => {
    if (nextId !== undefined) {
      void acknowledge(nextId);
    }
  }, [nextId, acknowledge]);

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.target instanceof HTMLInputElement && event.target.type !== 'checkbox') {
      return;
    }
    const current = visible[focusIndex];
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        move(focusIndex + 1);
        break;
      case 'ArrowUp':
        event.preventDefault();
        move(focusIndex - 1);
        break;
      case 'Home':
        event.preventDefault();
        move(0);
        break;
      case 'End':
        event.preventDefault();
        move(visible.length - 1);
        break;
      case 'Enter':
        if (current !== undefined) {
          event.preventDefault();
          open(current.id);
        }
        break;
      case 'a':
      case 'A':
        if (!event.ctrlKey && !event.metaKey && !event.altKey) {
          event.preventDefault();
          ackNext();
        }
        break;
      default:
        break;
    }
  };

  const onSelect = useCallback((id: string, on: boolean) => {
    setSelected((previous) => {
      const next = new Set(previous);
      if (on) {
        next.add(id);
      } else {
        next.delete(id);
      }
      return next;
    });
  }, []);
  const onAck = useCallback((id: string) => void acknowledge(id), [acknowledge]);

  return (
    <section aria-label={t('alarms.console')} data-testid="alarm-console" className="flex h-full flex-col gap-2">
      {/* In a low panel the counters and filters give way and scroll, so that a row of the list always shows. */}
      <div className="flex min-h-0 flex-col gap-2 overflow-y-auto">
        <div className="flex shrink-0 flex-wrap items-center justify-between gap-2">
          <Counters counts={counts} quick={quick} onQuick={setQuick} />
          <div className="flex gap-1 text-xs">
            <button
              type="button"
              data-testid="alarm-ack-next"
              className="rounded border border-wp-border px-2 py-0.5 disabled:opacity-50 disabled:cursor-not-allowed"
              onClick={ackNext}
              disabled={next === undefined}
              title={
                next === undefined && nextMostUrgent(visible) !== undefined
                  ? t('alarms.refused.acknowledgeAny')
                  : undefined
              }
            >
              {t('alarms.actions.acknowledgeNext')}
            </button>
            <button
              type="button"
              data-testid="alarm-ack-selected"
              className="rounded border border-wp-border px-2 py-0.5 disabled:opacity-50 disabled:cursor-not-allowed"
              disabled={!selectedAllowed}
              title={selected.size > 0 && !selectedAllowed ? t('alarms.refused.acknowledgeAny') : undefined}
              onClick={() => {
                void acknowledgeMany([...selected]).then(() => setSelected(new Set()));
              }}
            >
              {t('alarms.actions.acknowledgeSelected', { count: selected.size })}
            </button>
          </div>
        </div>
        {/* Remounted when the applied filters change (preset, reset), so the draft starts from them. */}
        <Filters key={JSON.stringify(filters)} value={filters} onApply={setFilters} />
      </div>
      {/* Not in the part that scrolls: whoever sees the list sees that it is not current. */}
      {liveStale ? <StaleNote /> : null}
      <div
        role="grid"
        aria-label={t('alarms.list')}
        aria-rowcount={visible.length + 1}
        aria-busy={!source.ready}
        tabIndex={0}
        onKeyDown={onKeyDown}
        data-testid="alarm-list"
        className="flex min-h-[4.5rem] flex-1 flex-col overflow-hidden rounded border border-wp-border focus:outline focus:outline-2 focus:outline-wp-primary"
      >
        <div
          role="row"
          aria-rowindex={1}
          className="flex gap-2 border-b border-wp-border px-1 text-xs text-wp-text-muted"
        >
          <span role="columnheader" className="w-24">
            {t('alarms.columns.priority')}
          </span>
          <span role="columnheader" className="w-40">
            {t('alarms.columns.time')}
          </span>
          {showSite ? (
            <span role="columnheader" className="w-24" data-testid="alarm-site-header">
              {t('alarms.columns.site')}
            </span>
          ) : null}
          <span role="columnheader" className="w-40">
            {t('alarms.columns.source')}
          </span>
          <span role="columnheader" className="w-48">
            {t('alarms.columns.location')}
          </span>
          <span role="columnheader" className="flex-1">
            {t('alarms.columns.title')}
          </span>
          <span role="columnheader" className="w-32">
            {t('alarms.columns.state')}
          </span>
          <span role="columnheader" className="w-28">
            {t('alarms.columns.owner')}
          </span>
          <span role="columnheader" className="w-12">
            {t('alarms.columns.count')}
          </span>
          <span role="columnheader" className="w-16">
            {t('alarms.columns.actions')}
          </span>
        </div>
        <div ref={scroller} className="relative min-h-0 flex-1 overflow-auto" data-testid="alarm-scroller">
          {visible.length === 0 ? (
            <p role="status" className="p-2 text-sm text-wp-text-muted">
              {source.ready ? t('alarms.empty') : t('alarms.loading')}
            </p>
          ) : (
            <div style={{ height: virtualizer.getTotalSize(), position: 'relative' }}>
              {virtualizer.getVirtualItems().map((item) => {
                const alarm = visible[item.index];
                if (alarm === undefined) {
                  return null;
                }
                const site = showSite ? siteOf?.(alarm) : undefined;
                return (
                  <div
                    key={alarm.id}
                    style={{
                      position: 'absolute',
                      top: 0,
                      insetInlineStart: 0,
                      width: '100%',
                      height: item.size,
                      transform: `translateY(${item.start}px)`,
                    }}
                  >
                    <AlarmRow
                      alarm={alarm}
                      index={item.index}
                      focused={item.index === focusIndex}
                      selected={selected.has(alarm.id)}
                      {...(site === undefined ? {} : { site })}
                      onSelect={onSelect}
                      onAcknowledge={onAck}
                      onOpen={open}
                      onFocus={setFocus}
                    />
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </div>
    </section>
  );
}
