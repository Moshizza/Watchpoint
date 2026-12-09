import { useId, useState } from 'react';
import { useOperationText } from '../commands/text.ts';
import { categories, historyOnlyFilters, severities, type EventFilters as Filters } from './model.ts';

export interface EventFiltersProps {
  value: Filters;
  onChange: (value: Filters) => void;
  /** Live mode: the history-only filters (text, tag, person, operator) are disabled. */
  live: boolean;
  /** `operate.personalData.view`: the person reference filter is offered only with it. */
  canFilterPersons: boolean;
  /** Fixed by the embedding page (device page tab): the device filter is hidden. */
  fixedEntity?: boolean;
}

function list(text: string): string[] | undefined {
  const items = text
    .split(',')
    .map((s) => s.trim())
    .filter((s) => s !== '');
  return items.length === 0 ? undefined : items;
}

/** The journal filters (UIO §11): time is chosen by the history range, the rest here. */
export function EventFilters({ value, onChange, live, canFilterPersons, fixedEntity = false }: EventFiltersProps) {
  const { t } = useOperationText();
  const base = useId();
  // What the user typed in the comma-separated fields, so a trailing comma survives the parse.
  const [drafts, setDrafts] = useState<Partial<Record<keyof Filters, string>>>({});
  const set = (patch: { [K in keyof Filters]?: Filters[K] | undefined }) => {
    // Empty values are dropped, so the filter object only holds what is set.
    const merged: Record<string, unknown> = { ...value, ...patch };
    onChange(Object.fromEntries(Object.entries(merged).filter(([, v]) => v !== undefined && v !== '')) as Filters);
  };
  const disabled = (name: keyof Filters) => live && historyOnlyFilters.includes(name);
  const textField = (name: 'text' | 'person' | 'operator') => (
    <div className="flex flex-col gap-1" key={name}>
      <label htmlFor={`${base}-${name}`} className="text-xs">
        {t(`eventJournal.filters.${name}`)}
      </label>
      <input
        id={`${base}-${name}`}
        data-testid={`event-filter-${name}`}
        disabled={disabled(name)}
        value={value[name] ?? ''}
        onChange={(e) => set({ [name]: e.target.value })}
        className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm disabled:opacity-50"
      />
    </div>
  );
  // Ids and event paths are typed comma-separated until the explorer pickers (T1.23) can be embedded here.
  const listField = (name: 'kind' | 'location' | 'server' | 'entity' | 'tag') => (
    <div className="flex flex-col gap-1" key={name}>
      <label htmlFor={`${base}-${name}`} className="text-xs">
        {t(`eventJournal.filters.${name === 'entity' ? 'device' : name}`)}
      </label>
      <input
        id={`${base}-${name}`}
        data-testid={`event-filter-${name}`}
        disabled={disabled(name)}
        value={drafts[name] ?? (value[name] ?? []).join(', ')}
        onChange={(e) => {
          setDrafts({ ...drafts, [name]: e.target.value });
          set({ [name]: list(e.target.value) });
        }}
        className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm disabled:opacity-50"
      />
    </div>
  );
  return (
    <div className="flex flex-wrap items-end gap-3" data-testid="event-filters">
      {textField('text')}
      <div className="flex flex-col gap-1">
        <label htmlFor={`${base}-category`} className="text-xs">
          {t('eventJournal.filters.category')}
        </label>
        <select
          id={`${base}-category`}
          data-testid="event-filter-category"
          value={value.category?.[0] ?? ''}
          onChange={(e) => set({ category: e.target.value === '' ? undefined : [e.target.value] })}
          className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
        >
          <option value="">{t('eventJournal.filters.any')}</option>
          {categories.map((c) => (
            <option key={c} value={c}>
              {t(`eventJournal.category.${c}`)}
            </option>
          ))}
        </select>
      </div>
      {listField('kind')}
      <div className="flex flex-col gap-1">
        <label htmlFor={`${base}-severity`} className="text-xs">
          {t('eventJournal.filters.minSeverity')}
        </label>
        <select
          id={`${base}-severity`}
          data-testid="event-filter-minSeverity"
          value={value.minSeverity ?? ''}
          onChange={(e) => set({ minSeverity: (e.target.value || undefined) as Filters['minSeverity'] })}
          className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
        >
          <option value="">{t('eventJournal.filters.any')}</option>
          {severities.map((s) => (
            <option key={s} value={s}>
              {t(`eventJournal.severity.${s}`)}
            </option>
          ))}
        </select>
      </div>
      {listField('location')}
      {listField('server')}
      {fixedEntity ? null : listField('entity')}
      {listField('tag')}
      {canFilterPersons ? textField('person') : null}
      {textField('operator')}
    </div>
  );
}
