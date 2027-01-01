import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { Button, Card, Table } from '@watchpoint/ui';
import { TriangleAlert } from 'lucide-react';
import { useState } from 'react';
import { ChangeSign, type ChangeKind } from '../shared/ChangeSign.tsx';
import type { DiffChange, Draft, DraftDiffEntry, EntryOperation, ObjectNames } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { useShown } from '../shared/shown.tsx';
import { ConflictResolver } from './ConflictResolver.tsx';
import { useDrafts } from './DraftProvider.tsx';

const changeKinds: Record<EntryOperation, ChangeKind> = { create: 'added', update: 'changed', delete: 'removed' };

/**
 * Side-by-side field diff of one entry: live value, draft value (design tokens, logical properties for RTL). Fields have
 * the labels of the editor of the `type`, ids of objects their `names`.
 */
export function FieldDiff(props: { changes: readonly DiffChange[]; type?: string; names?: ObjectNames | undefined }) {
  const t = useT('app');
  const shown = useShown(props.names);
  return (
    <Table data-testid="field-diff" className="table-fixed">
      <thead>
        <tr>
          <th scope="col">{t('config.diff.field')}</th>
          <th scope="col">{t('config.diff.before')}</th>
          <th scope="col">{t('config.diff.after')}</th>
        </tr>
      </thead>
      <tbody>
        {props.changes.map((change) => (
          <tr key={change.path} data-path={change.path} className="align-top">
            <th scope="row" className="text-start font-normal">
              <bdi>{shown.field(change.path, props.type)}</bdi>
            </th>
            <td className="text-wp-text-muted">{shown.value(change.before, change.path)}</td>
            <td className="font-semibold">{shown.value(change.after, change.path)}</td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}

/**
 * The changes of a draft grouped by object type (UIF §5.3): operation, object, base vs live version, the "changed
 * meanwhile" marker opening the conflict resolver, the field diff, and a revert button per entry.
 */
export function DiffView(props: { draft: Draft; readOnly?: boolean }) {
  const t = useT('app');
  const { api, typeOf, update } = useDrafts();
  const { draft } = props;
  const diff = useQuery({ queryKey: ['config', 'diff', draft.id, draft.version], queryFn: () => api.diff(draft.id) });
  const shown = useShown(diff.data?.names);
  const [resolving, setResolving] = useState<string | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);

  if (diff.error !== null) {
    return <PageError error={diff.error} />;
  }
  const items = diff.data?.items ?? [];
  const hidden = diff.data?.hiddenEntries ?? 0;
  const groups = new Map<string, DraftDiffEntry[]>();
  for (const item of items) {
    groups.set(item.ref.type, [...(groups.get(item.ref.type) ?? []), item]);
  }
  const typeName = (type: string) => {
    const known = typeOf(type);
    return known === undefined ? type : t(known.labelKey);
  };
  const revert = async (entryId: string) => {
    try {
      setError(undefined);
      update(await api.removeEntry(draft, entryId));
    } catch (failure) {
      setError(failure);
    }
  };

  return (
    <div data-testid="diff-view" className="flex flex-col gap-4">
      {error === undefined ? null : <PageError error={error} />}
      {diff.isSuccess && items.length === 0 && hidden === 0 ? (
        <p className="text-wp-text-muted">{t('config.diff.empty')}</p>
      ) : null}
      {hidden > 0 ? <p data-testid="diff-hidden">{t('config.diff.hidden', { count: hidden })}</p> : null}
      {[...groups.entries()].map(([type, entries]) => (
        <div key={type} data-testid="diff-group">
          <Card title={typeName(type)}>
            <ul className="flex flex-col gap-3">
              {entries.map((entry) => {
                const label = shown.name(entry.ref.id) ?? entry.ref.id;
                return (
                  <li
                    key={entry.entryId}
                    data-testid="diff-entry"
                    className="flex flex-col gap-2 rounded border border-wp-border p-3"
                  >
                    <div className="flex flex-wrap items-center gap-2">
                      <ChangeSign
                        kind={changeKinds[entry.operation]}
                        word={t(`config.diff.operation.${entry.operation}`)}
                      />
                      <span className="font-semibold">
                        <bdi>{label}</bdi>
                      </span>
                      <span className="text-xs text-wp-text-muted">
                        {t('config.diff.versions', {
                          base: entry.baseVersion ?? '—',
                          live: entry.liveVersion ?? '—',
                        })}
                      </span>
                      {entry.changedMeanwhile && props.readOnly !== true ? (
                        <Button
                          size="sm"
                          icon={<TriangleAlert aria-hidden="true" />}
                          data-testid="changed-meanwhile"
                          onClick={() => {
                            setResolving(entry.entryId);
                          }}
                        >
                          {t('config.diff.changedMeanwhile')}
                        </Button>
                      ) : null}
                      {props.readOnly === true ? null : (
                        <span className="flex flex-1 justify-end">
                          <Button size="sm" onClick={() => void revert(entry.entryId)}>
                            {t('config.diff.revert')}
                          </Button>
                        </span>
                      )}
                    </div>
                    {entry.changes.length > 0 ? (
                      <FieldDiff changes={entry.changes} type={entry.ref.type} names={diff.data?.names} />
                    ) : null}
                  </li>
                );
              })}
            </ul>
          </Card>
        </div>
      ))}
      {resolving === undefined ? null : (
        <ConflictResolver
          draft={draft}
          entryId={resolving}
          onClose={() => {
            setResolving(undefined);
          }}
          onResolved={() => {
            setResolving(undefined);
            void diff.refetch();
          }}
        />
      )}
    </div>
  );
}
