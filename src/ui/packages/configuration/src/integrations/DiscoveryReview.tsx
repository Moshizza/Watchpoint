import type { ColumnDef } from '@tanstack/react-table';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { DataGrid } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { LocationSelect } from '../registry/fields.tsx';
import { registryKeys, useLocationPaths, useNameText, useTagRecords } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { proposedLocation, reviewItems, subtree, type ReviewItem } from './discovery.ts';
import type { ImportOverride, Inventory, Reconciliation } from './integrationsApi.ts';
import { Mark } from './parts.tsx';
import { integrationKeys, useIntegrationsApi } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** What an import did: read back from the server, not assumed. */
export interface ImportSummary {
  requested: number;
  imported: number;
  /** Names of the devices the server did not import. */
  left: string[];
}

function RowCheck(props: {
  label: string;
  ids: readonly string[];
  selected: ReadonlySet<string>;
  onChange(on: boolean): void;
}) {
  const count = props.ids.filter((id) => props.selected.has(id)).length;
  const all = props.ids.length > 0 && count === props.ids.length;
  return (
    <input
      type="checkbox"
      aria-label={props.label}
      disabled={props.ids.length === 0}
      checked={all}
      ref={(element) => {
        if (element !== null) {
          element.indeterminate = count > 0 && !all;
        }
      }}
      onChange={(event) => {
        props.onChange(event.target.checked);
      }}
    />
  );
}

/**
 * Review and import of discovered devices (UIF §7.2, step 6): the tree of servers and devices, selection of all, none
 * or a subtree, location and tags for the selection, unknown types flagged, then the import of exactly the selection.
 */
export function DiscoveryReview(props: {
  connectionId: string;
  /** Where devices go without a choice of their own: the connection's location. */
  defaultLocation: string;
  inventory?: Inventory;
  reconciliation?: Reconciliation;
  onImported?(summary: ImportSummary): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const paths = useLocationPaths();
  const tags = useTagRecords().data;
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const edit = usePermission('config.registry.edit');
  const { connectionId, inventory, reconciliation, defaultLocation } = props;
  const discovered = useQuery({
    queryKey: integrationKeys.discovered(connectionId),
    queryFn: () => integrations.discovered(connectionId),
  });
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [overrides, setOverrides] = useState<Readonly<Record<string, ImportOverride>>>({});
  const [location, setLocation] = useState<string | undefined>(undefined);
  const [picked, setPicked] = useState<readonly string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const [summary, setSummary] = useState<ImportSummary | undefined>(undefined);

  // No rows before the list answers: from the inventory alone, every device would show as registered.
  const items = useMemo(
    () => (discovered.data === undefined ? [] : reviewItems(discovered.data, inventory, reconciliation)),
    [discovered.data, inventory, reconciliation],
  );
  const devices = useMemo(
    () => new Map(items.filter((item) => item.kind === 'device').map((item) => [item.nativeId, item])),
    [items],
  );
  const importable = useMemo(
    () => [...devices.values()].filter((item) => item.status === 'importable').map((item) => item.nativeId),
    [devices],
  );
  // Only what is still importable: the list may have changed since the click.
  const chosen = importable.filter((id) => selected.has(id));
  const unknownCount = items.filter((item) => item.status === 'unknownType').length;

  const columns = useMemo<ColumnDef<ReviewItem, unknown>[]>(() => {
    const tagNames = new Map((tags ?? []).map((tag) => [tag.id, nameText(tag.name)]));
    return [
      {
        id: 'select',
        size: 32,
        enableSorting: false,
        header: '',
        cell: ({ row }) => {
          const ids = subtree(items, items.indexOf(row.original));
          return (
            <RowCheck
              label={t('config.integrations.review.select', { name: row.original.name })}
              ids={ids}
              selected={selected}
              onChange={(on) => {
                setSelected((current) => {
                  const next = new Set(current);
                  for (const id of ids) {
                    if (on) {
                      next.add(id);
                    } else {
                      next.delete(id);
                    }
                  }
                  return next;
                });
              }}
            />
          );
        },
      },
      {
        id: 'name',
        enableSorting: false,
        header: t('config.integrations.review.name'),
        cell: ({ row }) => (
          <span
            style={{ paddingInlineStart: `${row.original.depth * 1.25}rem` }}
            className={row.original.kind === 'server' ? 'font-medium' : ''}
          >
            {row.original.name}
          </span>
        ),
      },
      {
        id: 'type',
        enableSorting: false,
        header: t('config.integrations.review.type'),
        cell: ({ row }) => (row.original.typeId === '' ? '' : texts.typeName(row.original.typeId)),
      },
      {
        id: 'nativeId',
        enableSorting: false,
        header: t('config.integrations.review.nativeId'),
        cell: ({ row }) => (
          <code dir="ltr" className="text-xs">
            {row.original.nativeId}
          </code>
        ),
      },
      {
        id: 'location',
        enableSorting: false,
        header: t('config.integrations.review.location'),
        cell: ({ row }) => {
          if (row.original.kind === 'server' || row.original.status !== 'importable') {
            return '';
          }
          const place = proposedLocation(row.original.nativeId, devices, selected, overrides, defaultLocation);
          return place === 'parent' ? t('config.integrations.review.withParent') : (paths.get(place) ?? place);
        },
      },
      {
        id: 'tags',
        enableSorting: false,
        header: t('config.integrations.review.tags'),
        cell: ({ row }) =>
          (overrides[row.original.nativeId]?.tags ?? []).map((id) => tagNames.get(id) ?? id).join(', '),
      },
      {
        id: 'status',
        enableSorting: false,
        header: t('config.integrations.review.status'),
        cell: ({ row }) =>
          row.original.status === 'unknownType' ? (
            <Mark tone="bad" testId={`unknown-${row.original.nativeId}`}>
              {t('config.integrations.review.unknownType')}
            </Mark>
          ) : row.original.kind === 'server' ? null : row.original.status === 'registered' ? (
            <Mark tone="off">{t('config.integrations.review.registered')}</Mark>
          ) : (
            <Mark tone="info">{t('config.integrations.review.new')}</Mark>
          ),
      },
    ];
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture, as `t` does
  }, [t, texts, items, devices, selected, overrides, defaultLocation, paths, tags]);

  const override = (patch: ImportOverride) => {
    setOverrides((current) => {
      const next = { ...current };
      for (const id of chosen) {
        next[id] = { ...next[id], ...patch };
      }
      return next;
    });
  };
  const run = async () => {
    setBusy(true);
    setError(undefined);
    try {
      await integrations.importDiscovered(connectionId, {
        nativeIds: chosen,
        overrides: Object.fromEntries(
          chosen.flatMap((id) => (overrides[id] === undefined ? [] : [[id, overrides[id]]])),
        ),
        defaultLocation,
      });
      const after = new Map((await integrations.discovered(connectionId)).map((record) => [record.nativeId, record]));
      const left = chosen.filter((id) => {
        const record = after.get(id);
        return record !== undefined && record.status !== 'imported';
      });
      const done: ImportSummary = {
        requested: chosen.length,
        imported: chosen.length - left.length,
        left: left.map((id) => devices.get(id)?.name ?? id),
      };
      setSummary(done);
      setSelected(new Set());
      queryClient.setQueryData(integrationKeys.discovered(connectionId), [...after.values()]);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['registry', 'devices'] }),
        queryClient.invalidateQueries({ queryKey: registryKeys.servers }),
        queryClient.invalidateQueries({ queryKey: integrationKeys.servers(connectionId) }),
      ]);
      props.onImported?.(done);
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  if (discovered.error !== null) {
    return <PageError error={discovered.error} />;
  }
  return (
    <section
      aria-label={t('config.integrations.review.title')}
      className="flex min-h-0 flex-col gap-3"
      data-testid="discovery-review"
    >
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <button
          type="button"
          className={buttonClass}
          onClick={() => {
            setSelected(new Set(importable));
          }}
        >
          {t('config.integrations.review.all')}
        </button>
        <button
          type="button"
          className={buttonClass}
          onClick={() => {
            setSelected(new Set());
          }}
        >
          {t('config.integrations.review.none')}
        </button>
        <span data-testid="review-count">
          {t('config.integrations.review.selected', { count: chosen.length, total: importable.length })}
        </span>
        {unknownCount === 0 ? null : (
          <span className="text-wp-state-alarm-fg">
            {t('config.integrations.review.unknownCount', { count: unknownCount })}
          </span>
        )}
      </div>
      <DataGrid
        data={items}
        columns={columns}
        isLoading={discovered.isLoading}
        getRowId={(item) => `${item.kind}:${item.nativeId}`}
      />
      <fieldset disabled={chosen.length === 0} className="flex flex-wrap items-end gap-4 text-sm">
        <legend className="font-medium">{t('config.integrations.review.forSelection')}</legend>
        <div className="flex items-end gap-2">
          <LocationSelect
            value={location}
            empty={t('config.integrations.review.pickLocation')}
            label={t('config.integrations.review.location')}
            onChange={setLocation}
          />
          <button
            type="button"
            className={buttonClass}
            disabled={location === undefined}
            onClick={() => {
              if (location !== undefined) {
                override({ locationId: location });
              }
            }}
          >
            {t('config.integrations.review.setLocation')}
          </button>
        </div>
        <div className="flex flex-wrap items-end gap-2">
          {(tags ?? []).map((tag) => (
            <label key={tag.id} className="flex items-center gap-1">
              <input
                type="checkbox"
                checked={picked.includes(tag.id)}
                onChange={(event) => {
                  setPicked(event.target.checked ? [...picked, tag.id] : picked.filter((id) => id !== tag.id));
                }}
              />
              {nameText(tag.name)}
            </label>
          ))}
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              override({ tags: [...picked] });
            }}
          >
            {t('config.integrations.review.setTags')}
          </button>
        </div>
      </fieldset>
      {error === undefined ? null : <PageError error={error} />}
      {summary === undefined ? null : (
        <div role="status" className="text-sm" data-testid="import-summary">
          <p className="font-medium">
            {t('config.integrations.review.imported', { count: summary.imported, requested: summary.requested })}
          </p>
          {summary.left.length === 0 ? null : (
            <p className="text-wp-state-alarm-fg">
              {t('config.integrations.review.notImported', {
                names: summary.left.slice(0, 20).join(', '),
                count: summary.left.length,
              })}
            </p>
          )}
        </div>
      )}
      <div className="flex items-center justify-end gap-2">
        {edit.ready && !edit.allowed ? (
          <span className="text-sm text-wp-text-muted">{t('config.integrations.review.needsRegistry')}</span>
        ) : null}
        <button
          type="button"
          className={primaryButtonClass}
          disabled={chosen.length === 0 || busy || !edit.allowed}
          onClick={() => void run()}
        >
          {t('config.integrations.review.import', { count: chosen.length })}
        </button>
      </div>
    </section>
  );
}
