import { useVirtualizer } from '@tanstack/react-virtual';
import { Badge, Button, Checkbox, cn, Field, focusRing, Popover, Select, TextInput } from '@watchpoint/ui';
import { SlidersHorizontal } from 'lucide-react';
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { usePreferences } from '../shared/preferences.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { fallbackRect, observeWithFallback } from '../shared/virtual.ts';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { useAcknowledge } from './actions.ts';
import { AlarmRow, parts } from './AlarmRow.tsx';
import { useAlarms } from './AlarmsContext.tsx';
import { useLiveAlarms } from './hooks.ts';
import {
  alarmLiveFilter,
  alarmStates,
  compareAlarms,
  countAlarms,
  defaultBands,
  isUnacknowledged,
  matchesQuick,
  nextMostUrgent,
  type AlarmFilters,
  type AlarmItem,
  type AlarmPreset,
  type AlarmState,
  type QuickFilter,
} from './model.ts';
import { useAlarmText } from './text.ts';

const rowHeight = 60;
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
      <Button
        key={key}
        size="sm"
        variant="quiet"
        aria-pressed={pressed}
        data-testid={`alarm-counter-${key}`}
        // Nothing of a kind is nothing to look at.
        className={value === 0 && !pressed ? 'px-2.5 text-wp-text-muted' : 'px-2.5 text-wp-text'}
        onClick={() => props.onQuick(pressed ? undefined : filter)}
      >
        {label} <span data-testid="alarm-counter-value">{value}</span>
      </Button>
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

function Filters(props: { value: AlarmFilters; onApply(filters: AlarmFilters): void; onDone(): void }) {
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
  const range = (key: 'minPriority' | 'maxPriority') => (
    <Field label={t(`alarms.filters.${key}`)}>
      <TextInput
        type="number"
        min={1}
        max={1000}
        data-testid={`alarm-filter-${key}`}
        value={draft[key] ?? ''}
        onChange={(e) => update({ [key]: numberOrUndefined(e.target.value) })}
      />
    </Field>
  );
  return (
    <form
      aria-label={t('alarms.filters.label')}
      className="flex w-96 max-w-full flex-col gap-4"
      onSubmit={(e) => {
        e.preventDefault();
        props.onApply(draft);
        props.onDone();
      }}
    >
      <Field label={t('alarms.presets.label')}>
        <Select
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
        </Select>
      </Field>
      <div className="grid grid-cols-2 gap-3">
        {range('minPriority')}
        {range('maxPriority')}
        <Field label={t('alarms.filters.state')}>
          <Select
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
          </Select>
        </Field>
        <Field label={t('alarms.filters.category')}>
          <Select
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
          </Select>
        </Field>
      </div>
      <Field label={t('alarms.filters.location')}>
        <TextInput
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
      </Field>
      <div className="grid grid-cols-2">
        <Checkbox
          data-testid="alarm-filter-mine"
          checked={draft.mine === true}
          onChange={(e) => update({ mine: e.target.checked ? true : undefined })}
        >
          {t('alarms.filters.mine')}
        </Checkbox>
        <Checkbox
          data-testid="alarm-filter-unassigned"
          checked={draft.unassigned === true}
          onChange={(e) => update({ unassigned: e.target.checked ? true : undefined })}
        >
          {t('alarms.filters.unassigned')}
        </Checkbox>
      </div>
      <div className="flex justify-end gap-2">
        <Button
          variant="quiet"
          data-testid="alarm-filter-reset"
          onClick={() => {
            setDraft({});
            props.onApply({});
          }}
        >
          {t('alarms.filters.reset')}
        </Button>
        <Button type="submit" variant="primary" data-testid="alarm-filter-apply">
          {t('alarms.filters.apply')}
        </Button>
      </div>
      <div className="flex items-center gap-2 border-t border-wp-border pt-4">
        <TextInput
          aria-label={t('alarms.presets.name')}
          placeholder={t('alarms.presets.name')}
          data-testid="alarm-preset-name"
          value={name}
          onChange={(e) => setName(e.target.value)}
        />
        <Button
          data-testid="alarm-preset-save"
          disabled={name.trim() === ''}
          onClick={() => {
            savePresets([...presets.filter((p) => p.name !== name.trim()), { name: name.trim(), filters: draft }]);
            setName('');
          }}
        >
          {t('alarms.presets.save')}
        </Button>
      </div>
    </form>
  );
}

const Column = ({ label, hidden }: { label: string; hidden?: boolean }) => (
  <span role="columnheader" className={hidden === true ? 'sr-only' : 'truncate'}>
    {label}
  </span>
);

export interface AlarmConsoleProps {
  /** Federation: the site of each alarm; the column is hidden with a single site (UIO-U-067). */
  siteOf?: (alarm: AlarmItem) => string | undefined;
  /** Beside the buttons at its head. */
  actions?: ReactNode;
}

/**
 * The alarm console (UIO §7, bottom panel): counters bar, filters (sent to the `alarms` subscription), saved presets,
 * the virtualised list in the default order, acknowledge (row, selection, next most urgent with `A`), keyboard
 * navigation (↑/↓, Enter opens the details).
 */
export function AlarmConsole({ siteOf, actions }: AlarmConsoleProps) {
  const { t } = useAlarmText();
  const { live: all, me, open } = useAlarms();
  const liveStale = useLiveStale();
  const [filters, setFilters] = useState<AlarmFilters>({});
  const subscription = alarmLiveFilter(filters);
  const filtered = Object.keys(subscription).length > 0;
  const own = useLiveAlarms(filtered ? subscription : undefined);
  const source = filtered ? own : all;
  const [quick, setQuick] = useState<QuickFilter>();
  const [filtering, setFiltering] = useState(false);
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [focus, setFocus] = useState(0);
  const { acknowledge, acknowledgeMany } = useAcknowledge();

  const sorted = useMemo(() => [...source.items.values()].sort(compareAlarms), [source.items]);
  const counts = useMemo(() => countAlarms(sorted, me), [sorted, me]);
  const visible = useMemo(() => sorted.filter((a) => matchesQuick(a, quick, me)), [sorted, quick, me]);
  // The sentence at the head is about every alarm that waits, not only about those the filters let through.
  const waiting = useMemo(() => [...all.items.values()].filter(isUnacknowledged), [all.items]);
  const hidden = useMemo(() => {
    const shown = new Set(visible.map((alarm) => alarm.id));
    return source.ready ? waiting.filter((alarm) => !shown.has(alarm.id)).length : 0;
  }, [waiting, visible, source.ready]);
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
    const target = event.target as HTMLElement;
    // What is written in a field belongs to the field, and Enter on a button to the button. A letter means nothing to a button or a
    // checkbox, so `A` works from there too.
    if (
      target.matches('input:not([type=checkbox]), select, textarea') ||
      (event.key === 'Enter' && target.closest('button, a') !== null)
    ) {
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
          // A key that is held down is one decision, not one for each alarm.
          if (!event.repeat) {
            ackNext();
          }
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
      {/* In a low panel the counters give way and scroll, so that a row of the list always shows. */}
      <div className="flex min-h-0 flex-col gap-1 overflow-y-auto p-0.5">
        <div className="flex shrink-0 flex-wrap items-center gap-2">
          <h2 className="me-auto text-base font-bold">
            {hidden > 0
              ? t('alarms.waitingHidden', { count: waiting.length, hidden })
              : t('alarms.waiting', { count: waiting.length })}
          </h2>
          <Button
            size="sm"
            data-testid="alarm-ack-next"
            onClick={ackNext}
            disabled={next === undefined}
            title={
              next === undefined && nextMostUrgent(visible) !== undefined
                ? t('alarms.refused.acknowledgeAny')
                : undefined
            }
          >
            {t('alarms.actions.acknowledgeNext')}
          </Button>
          <Button
            size="sm"
            data-testid="alarm-ack-selected"
            disabled={!selectedAllowed}
            title={selected.size > 0 && !selectedAllowed ? t('alarms.refused.acknowledgeAny') : undefined}
            onClick={() => {
              void acknowledgeMany([...selected]).then(() => setSelected(new Set()));
            }}
          >
            {t('alarms.actions.acknowledgeSelected', { count: selected.size })}
          </Button>
          <Popover
            label={t('alarms.filters.label')}
            align="end"
            open={filtering}
            onOpenChange={setFiltering}
            trigger={
              <Button size="sm" data-testid="alarm-filter-open" icon={<SlidersHorizontal aria-hidden="true" />}>
                {t('alarms.filters.open')}
                {filtered && <Badge>{Object.keys(subscription).length}</Badge>}
              </Button>
            }
          >
            {/* Remounted when the applied filters change (preset, reset), so the draft starts from them. */}
            <Filters
              key={JSON.stringify(filters)}
              value={filters}
              onApply={setFilters}
              onDone={() => setFiltering(false)}
            />
          </Popover>
          {actions}
        </div>
        <Counters counts={counts} quick={quick} onQuick={setQuick} />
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
        className={cn('@container flex min-h-24 flex-1 flex-col overflow-hidden rounded', focusRing)}
      >
        <div
          role="row"
          aria-rowindex={1}
          className={cn(parts.row, 'h-auto! border-x border-transparent pb-1 text-xs text-wp-text-muted')}
        >
          <div className={cn(parts.what, 'gap-2')}>
            <Column label={t('alarms.columns.select')} hidden />
            <Column label={t('alarms.columns.title')} />
            <Column label={t('alarms.columns.source')} />
            <Column label={t('alarms.columns.location')} />
          </div>
          <div className={cn(parts.when, 'flex-row gap-2')}>
            <Column label={t('alarms.columns.priority')} />
            <Column label={t('alarms.columns.time')} />
          </div>
          {showSite ? (
            <span role="columnheader" className="w-24" data-testid="alarm-site-header">
              {t('alarms.columns.site')}
            </span>
          ) : null}
          <div className={cn(parts.who, 'flex-row gap-2')}>
            <Column label={t('alarms.columns.state')} />
            <Column label={t('alarms.columns.owner')} />
          </div>
          <span role="columnheader" className={parts.count}>
            {t('alarms.columns.count')}
          </span>
          <span role="columnheader" className={parts.actions}>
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
                      paddingBlockEnd: 4,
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
