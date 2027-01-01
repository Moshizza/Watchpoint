import { useT } from '@watchpoint/i18n';
import { useEffect, useState } from 'react';
import type { Draft, Rebase } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { Dialog, buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { valueAt, withValueAt } from '../shared/problems.ts';
import { useShown } from '../shared/shown.tsx';
import { useDrafts } from './DraftProvider.tsx';

type Choice = { kind: 'live' } | { kind: 'mine' } | { kind: 'edit'; text: string };

/** The text a person edits: the value as it is stored. */
const raw = (value: unknown) => (value === undefined ? '—' : JSON.stringify(value));

/**
 * Resolves the conflicts of one entry with live (UIF §5.6): CFG's three-way merge gives the merged document and the
 * conflicting paths; per path the user keeps live or mine, or edits the value; the resolution rebases the entry on
 * the live version.
 */
export function ConflictResolver(props: {
  draft: Draft;
  entryId: string;
  onClose: () => void;
  onResolved: () => void;
}) {
  const t = useT('app');
  const { api, update } = useDrafts();
  const [rebase, setRebase] = useState<Rebase | undefined>(undefined);
  const [choices, setChoices] = useState<Record<string, Choice>>({});
  const [error, setError] = useState<unknown>(undefined);
  const { draft, entryId, onResolved } = props;
  const shown = useShown(rebase?.names);
  const type = draft.entries.find((entry) => entry.entryId === entryId)?.ref.type;

  useEffect(() => {
    let active = true;
    void (async () => {
      try {
        const result = await api.rebase(draft, entryId);
        if (!active) {
          return;
        }
        if (result.conflicts.length === 0) {
          // Merged without conflict: the entry is already based on the live version.
          update(result.draft);
          onResolved();
          return;
        }
        setRebase(result);
      } catch (failure) {
        if (active) {
          setError(failure);
        }
      }
    })();
    return () => {
      active = false;
    };
    // The merge is computed once per opening.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const choiceOf = (path: string): Choice => choices[path] ?? { kind: 'mine' };
  const resolve = async () => {
    if (rebase === undefined) {
      return;
    }
    try {
      setError(undefined);
      let resolved = rebase.merged;
      for (const path of rebase.conflicts) {
        const choice = choiceOf(path);
        const value =
          choice.kind === 'live'
            ? valueAt(rebase.live, path)
            : choice.kind === 'mine'
              ? valueAt(rebase.mine, path)
              : (JSON.parse(choice.text) as unknown);
        resolved = withValueAt(resolved, path, value);
      }
      const result = await api.rebase(rebase.draft, entryId, resolved);
      update(result.draft);
      onResolved();
    } catch (failure) {
      setError(failure);
    }
  };

  return (
    <Dialog
      title={t('config.conflicts.title')}
      onClose={props.onClose}
      testId="conflict-resolver"
      wide
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.cancel')}
          </button>
          <button
            type="button"
            className={primaryButtonClass}
            disabled={rebase === undefined}
            onClick={() => void resolve()}
          >
            {t('config.conflicts.apply')}
          </button>
        </>
      }
    >
      {error === undefined ? null : <PageError error={error} />}
      {rebase === undefined ? null : (
        <table className="w-full text-sm">
          <thead>
            <tr className="text-start">
              <th scope="col" className="text-start">
                {t('config.conflicts.field')}
              </th>
              <th scope="col" className="text-start">
                {t('config.conflicts.base')}
              </th>
              <th scope="col" className="text-start">
                {t('config.conflicts.live')}
              </th>
              <th scope="col" className="text-start">
                {t('config.conflicts.mine')}
              </th>
            </tr>
          </thead>
          <tbody>
            {rebase.conflicts.map((path) => {
              const choice = choiceOf(path);
              const field = shown.field(path, type);
              const pick = (next: Choice) => {
                setChoices((previous) => ({ ...previous, [path]: next }));
              };
              return (
                <tr key={path} data-testid="conflict-row" data-path={path} className="align-top">
                  <th scope="row" className="text-start">
                    <bdi>{field}</bdi>
                  </th>
                  <td>{shown.value(valueAt(rebase.base, path), path)}</td>
                  <td>
                    <label className="flex items-center gap-1">
                      <input
                        type="radio"
                        name={`choice-${path}`}
                        checked={choice.kind === 'live'}
                        onChange={() => {
                          pick({ kind: 'live' });
                        }}
                        aria-label={t('config.conflicts.keepLive', { field })}
                      />
                      {shown.value(valueAt(rebase.live, path), path)}
                    </label>
                  </td>
                  <td>
                    <label className="flex items-center gap-1">
                      <input
                        type="radio"
                        name={`choice-${path}`}
                        checked={choice.kind === 'mine'}
                        onChange={() => {
                          pick({ kind: 'mine' });
                        }}
                        aria-label={t('config.conflicts.keepMine', { field })}
                      />
                      {shown.value(valueAt(rebase.mine, path), path)}
                    </label>
                    <label className="mt-1 flex items-center gap-1">
                      <input
                        type="radio"
                        name={`choice-${path}`}
                        checked={choice.kind === 'edit'}
                        onChange={() => {
                          pick({ kind: 'edit', text: raw(valueAt(rebase.mine, path)) });
                        }}
                        aria-label={t('config.conflicts.edit', { field })}
                      />
                      {t('config.conflicts.editShort')}
                    </label>
                    {choice.kind === 'edit' ? (
                      <textarea
                        dir="ltr"
                        aria-label={t('config.conflicts.value', { field })}
                        value={choice.text}
                        onChange={(event) => {
                          pick({ kind: 'edit', text: event.target.value });
                        }}
                        className="w-full rounded border border-wp-border bg-wp-surface font-mono"
                      />
                    ) : null}
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
    </Dialog>
  );
}
