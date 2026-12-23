import type { ColumnDef, SortingState } from '@tanstack/react-table';
import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { DataGrid } from '@watchpoint/ui';
import { useMemo, useState, type ReactNode } from 'react';
import { useSearchParams } from 'react-router';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDraftMark } from '../drafts/DraftProvider.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { BulkEditDialog } from './BulkEditDialog.tsx';
import { ImportExportDialog } from './ImportExportDialog.tsx';
import { useDevicePages, useLocationPaths, useNameText, useServerRecords, useTagRecords } from './queries.ts';
import type { DeviceFilters, DeviceRecord } from './registryApi.ts';
import { registryTypes } from './registryTypes.ts';

export const inputClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Grid columns the REG API sorts on (`DeviceQuery.SortFields`); the others are not sortable. */
const sortFields: Record<string, string> = { name: 'name', type: 'type', location: 'location' };

/** The REG `sort` parameter of the grid's sorting (`-` first for descending). */
export function sortOf(sorting: SortingState): string | undefined {
  const first = sorting[0];
  const field = first === undefined ? undefined : sortFields[first.id];
  return field === undefined || first === undefined ? undefined : `${first.desc ? '-' : ''}${field}`;
}

function DraftCell(props: { id: string }) {
  const t = useT('app');
  const mark = useDraftMark({ type: registryTypes.device, id: props.id });
  return mark === undefined ? null : <span data-testid={`draft-${props.id}`}>{t(`config.drafts.mark.${mark}`)}</span>;
}

/** A tri-state filter: any / yes / no. */
function BoolFilter(props: {
  id: string;
  label: string;
  value: boolean | undefined;
  onChange(v: boolean | undefined): void;
}) {
  const t = useT('app');
  return (
    <label className="flex items-center gap-1 text-sm">
      {props.label}
      <select
        id={props.id}
        className={inputClass}
        value={props.value === undefined ? '' : String(props.value)}
        onChange={(event) => {
          props.onChange(event.target.value === '' ? undefined : event.target.value === 'true');
        }}
      >
        <option value="">{t('config.registry.filters.any')}</option>
        <option value="true">{t('config.registry.filters.yes')}</option>
        <option value="false">{t('config.registry.filters.no')}</option>
      </select>
    </label>
  );
}

/**
 * The devices of the grid as rows (virtualised `DataGrid`, UIF-U-070): selection checkbox, name with its draft mark
 * linking to the editor, type, location path, server, tags, flags.
 */
export function DevicesTable(props: {
  devices: DeviceRecord[];
  hasNextPage?: boolean;
  isLoading?: boolean;
  onFetchNextPage?: () => void;
  onSortingChange?: (sorting: SortingState) => void;
  onSelectionChange?: (devices: DeviceRecord[]) => void;
}) {
  const t = useT('app');
  const text = useNameText();
  const paths = useLocationPaths();
  const servers = useServerRecords().data;
  const tags = useTagRecords().data;
  const serverNames = useMemo(
    () => new Map((servers ?? []).map((server) => [server.id, text(server.displayName) || server.vendorName])),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `text` follows the culture, servers carry resolved names
    [servers],
  );
  const tagNames = useMemo(() => new Map((tags ?? []).map((tag) => [tag.id, tag.key])), [tags]);
  const flag = (value: boolean): ReactNode => (value ? t('config.registry.filters.yes') : '');
  const columns = useMemo<ColumnDef<DeviceRecord, unknown>[]>(
    () => [
      {
        id: 'select',
        enableSorting: false,
        header: ({ table }) => (
          <input
            type="checkbox"
            aria-label={t('config.registry.devices.selectAll')}
            checked={table.getIsAllRowsSelected()}
            onChange={table.getToggleAllRowsSelectedHandler()}
          />
        ),
        cell: ({ row }) => (
          <input
            type="checkbox"
            aria-label={t('config.registry.devices.select', { name: row.original.displayName })}
            checked={row.getIsSelected()}
            onChange={row.getToggleSelectedHandler()}
          />
        ),
        size: 32,
      },
      {
        id: 'name',
        accessorFn: (device) => device.displayName,
        header: t('config.registry.columns.name'),
        cell: ({ row }) => (
          <TabLink to={`/config/devices/${row.original.id}`}>
            <DraftLabel objectRef={{ type: registryTypes.device, id: row.original.id }}>
              {row.original.displayName}
            </DraftLabel>
          </TabLink>
        ),
      },
      {
        id: 'type',
        accessorFn: (device) => device.type.id,
        header: t('config.registry.columns.type'),
        cell: ({ row }) => row.original.type.id,
      },
      {
        id: 'location',
        accessorFn: (device) => device.locationId,
        header: t('config.registry.columns.location'),
        cell: ({ row }) => paths.get(row.original.locationId) ?? row.original.locationId,
      },
      {
        id: 'server',
        enableSorting: false,
        header: t('config.registry.columns.server'),
        cell: ({ row }) => serverNames.get(row.original.serverId) ?? row.original.serverId,
      },
      {
        id: 'tags',
        enableSorting: false,
        header: t('config.registry.columns.tags'),
        cell: ({ row }) => row.original.tags.map((id) => tagNames.get(id) ?? id).join(', '),
      },
      {
        id: 'enabled',
        enableSorting: false,
        header: t('config.registry.columns.enabled'),
        cell: ({ row }) => flag(row.original.enabled),
      },
      {
        id: 'maintenance',
        enableSorting: false,
        header: t('config.registry.columns.maintenance'),
        cell: ({ row }) => flag(row.original.maintenance),
      },
      {
        id: 'orphaned',
        enableSorting: false,
        header: t('config.registry.columns.orphaned'),
        cell: ({ row }) => flag(row.original.orphaned),
      },
      {
        id: 'draft',
        enableSorting: false,
        header: t('config.registry.columns.draft'),
        cell: ({ row }) => <DraftCell id={row.original.id} />,
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `t`/`flag` follow the culture of the page
    [paths, serverNames, tagNames],
  );
  return (
    <DataGrid
      data={props.devices}
      columns={columns}
      getRowId={(device) => device.id}
      {...(props.hasNextPage === undefined ? {} : { hasNextPage: props.hasNextPage })}
      {...(props.isLoading === undefined ? {} : { isLoading: props.isLoading })}
      {...(props.onFetchNextPage === undefined ? {} : { onFetchNextPage: props.onFetchNextPage })}
      {...(props.onSortingChange === undefined ? {} : { onSortingChange: props.onSortingChange })}
      {...(props.onSelectionChange === undefined ? {} : { onRowSelectionChange: props.onSelectionChange })}
    />
  );
}

/**
 * `/config/devices` (UIF §8): the devices grid with the REG filters as query parameters and server paging, the draft
 * markers of the active draft, selection for bulk edit, import/export. `?server=` opens it on the devices of a server.
 */
export function DevicesPage() {
  const t = useT('app');
  const server = useSearchParams()[0].get('server') ?? '';
  const [filters, setFilters] = useState<DeviceFilters>(server === '' ? {} : { server });
  const [linked, setLinked] = useState(server);
  if (linked !== server) {
    setLinked(server);
    setFilters(server === '' ? {} : { server });
  }
  const [selected, setSelected] = useState<DeviceRecord[]>([]);
  const [dialog, setDialog] = useState<'bulk' | 'import' | undefined>(undefined);
  const pages = useDevicePages(filters);
  const paths = useLocationPaths();
  const tags = useTagRecords().data ?? [];
  const servers = useServerRecords().data ?? [];
  const text = useNameText();
  const canEdit = usePermission('config.registry.edit').allowed;
  const devices = useMemo(() => pages.data?.pages.flatMap((page) => page.items) ?? [], [pages.data]);
  const set = (patch: { [K in keyof DeviceFilters]?: DeviceFilters[K] | undefined }) => {
    setFilters((current) => {
      const next = { ...current, ...patch } as DeviceFilters;
      for (const key of Object.keys(next) as (keyof DeviceFilters)[]) {
        if (next[key] === undefined || next[key] === '') {
          Reflect.deleteProperty(next, key);
        }
      }
      return next;
    });
  };
  const select = (key: 'location' | 'server' | 'tag', label: string, options: [string, string][]) => (
    <label className="flex items-center gap-1 text-sm">
      {label}
      <select
        className={inputClass}
        value={filters[key] ?? ''}
        onChange={(event) => {
          set({ [key]: event.target.value });
        }}
      >
        <option value="">{t('config.registry.filters.any')}</option>
        {options.map(([id, label]) => (
          <option key={id} value={id}>
            {label}
          </option>
        ))}
      </select>
    </label>
  );
  return (
    <ConfigPage
      path="/config/devices"
      title={t('config.sections.devices')}
      error={pages.error}
      toolbar={
        <>
          <span className="self-center text-sm" data-testid="selection-count">
            {t('config.registry.devices.selected', { count: selected.length })}
          </span>
          {canEdit ? (
            <button
              type="button"
              className={buttonClass}
              disabled={selected.length === 0}
              onClick={() => {
                setDialog('bulk');
              }}
            >
              {t('config.registry.bulk.open')}
            </button>
          ) : null}
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setDialog('import');
            }}
          >
            {t('config.registry.importExport.open')}
          </button>
        </>
      }
    >
      <form
        role="search"
        aria-label={t('config.registry.filters.title')}
        className="flex flex-wrap items-center gap-2"
        onSubmit={(event) => {
          event.preventDefault();
        }}
      >
        <input
          type="search"
          className={inputClass}
          aria-label={t('config.registry.filters.text')}
          placeholder={t('config.registry.filters.text')}
          value={filters.text ?? ''}
          onChange={(event) => {
            set({ text: event.target.value });
          }}
        />
        {select(
          'location',
          t('config.registry.columns.location'),
          [...paths.entries()].sort((a, b) => a[1].localeCompare(b[1])),
        )}
        {select(
          'server',
          t('config.registry.columns.server'),
          servers.map((server) => [server.id, text(server.displayName) || server.vendorName]),
        )}
        {select(
          'tag',
          t('config.registry.columns.tags'),
          tags.map((tag) => [tag.id, text(tag.name)]),
        )}
        <label className="flex items-center gap-1 text-sm">
          {t('config.registry.columns.type')}
          <input
            className={inputClass}
            value={filters.type ?? ''}
            onChange={(event) => {
              set({ type: event.target.value });
            }}
          />
        </label>
        <BoolFilter
          id="filter-enabled"
          label={t('config.registry.columns.enabled')}
          value={filters.enabled}
          onChange={(enabled) => {
            set({ enabled });
          }}
        />
        <BoolFilter
          id="filter-maintenance"
          label={t('config.registry.columns.maintenance')}
          value={filters.maintenance}
          onChange={(maintenance) => {
            set({ maintenance });
          }}
        />
        <BoolFilter
          id="filter-orphaned"
          label={t('config.registry.columns.orphaned')}
          value={filters.orphaned}
          onChange={(orphaned) => {
            set({ orphaned });
          }}
        />
      </form>
      <div className="min-h-0 flex-1">
        <DevicesTable
          devices={devices}
          hasNextPage={pages.hasNextPage}
          isLoading={pages.isFetching}
          onFetchNextPage={() => void pages.fetchNextPage()}
          onSortingChange={(sorting) => {
            set({ sort: sortOf(sorting) });
          }}
          onSelectionChange={setSelected}
        />
      </div>
      {dialog === 'bulk' ? (
        <BulkEditDialog
          devices={selected}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      ) : null}
      {dialog === 'import' ? (
        <ImportExportDialog
          type={registryTypes.device}
          selection={selected.map((device) => ({ type: registryTypes.device, id: device.id }))}
          onClose={() => {
            setDialog(undefined);
          }}
        />
      ) : null}
    </ConfigPage>
  );
}
