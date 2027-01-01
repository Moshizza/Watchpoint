import { Plus } from 'lucide-react';
import { Button, Field, Select, TextInput } from '@watchpoint/ui';
import { useQuery } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useState, type FormEvent } from 'react';
import { nameText } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { useDrafts } from './DraftProvider.tsx';

export const draftsListKey = ['config', 'drafts'] as const;

/** Picks the active draft among the caller's drafts, or none (quick edit), and creates drafts (UIF §5.1). */
export function DraftPicker() {
  const t = useT('app');
  const { culture } = useCulture();
  const { api, draftId, draft, select, settle, create } = useDrafts();
  const list = useQuery({ queryKey: draftsListKey, queryFn: () => api.listDrafts() });
  const [creating, setCreating] = useState(false);
  const [name, setName] = useState('');
  const [error, setError] = useState<unknown>(undefined);
  const items = (list.data?.items ?? []).filter((item) => item.status !== 'published' && item.status !== 'discarded');
  // The active draft is listed even before the list caught up with it.
  const options =
    draft !== undefined && !items.some((item) => item.id === draft.id)
      ? [{ id: draft.id, name: draft.name }, ...items]
      : items;

  /** What an editor has not saved yet belongs to the draft that is left; without one there is nothing to wait for. */
  const mayLeave = async () => draftId === undefined || (await settle());

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (name.trim() === '') {
      return;
    }
    try {
      setError(undefined);
      if (!(await mayLeave())) {
        return;
      }
      await create(name.trim());
      setCreating(false);
      setName('');
      await list.refetch();
    } catch (failure) {
      setError(failure);
    }
  };

  return (
    <div data-testid="draft-picker" className="flex flex-col gap-2 border-b border-wp-border p-3 text-sm">
      <Field label={t('config.drafts.active')}>
        <Select
          value={draftId ?? ''}
          onChange={(event) => {
            const next = event.target.value === '' ? undefined : event.target.value;
            void mayLeave().then((may) => {
              if (may) {
                select(next);
              }
            });
          }}
        >
          <option value="">{t('config.drafts.none')}</option>
          {options.map((item) => (
            <option key={item.id} value={item.id}>
              {nameText(item.name, culture)}
            </option>
          ))}
        </Select>
      </Field>
      {creating ? (
        <form onSubmit={(event) => void submit(event)} className="flex gap-2">
          <TextInput
            size="sm"
            aria-label={t('config.drafts.name')}
            value={name}
            onChange={(event) => {
              setName(event.target.value);
            }}
          />
          <Button type="submit" size="sm">
            {t('config.drafts.create')}
          </Button>
        </form>
      ) : (
        <Button
          variant="quiet"
          size="sm"
          className="self-start"
          icon={<Plus aria-hidden="true" />}
          onClick={() => {
            setCreating(true);
          }}
        >
          {t('config.drafts.new')}
        </Button>
      )}
      {error === undefined ? null : <PageError error={error} />}
    </div>
  );
}
