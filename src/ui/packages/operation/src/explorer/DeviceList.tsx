import { useCulture, useT } from '@watchpoint/i18n';
import { displayName, formatWpValue } from '@watchpoint/model';
import { useDeviceState, useDeviceStates } from '@watchpoint/live';
import { DataGrid, ErrorView, PropertyValue, StateBadge, type DataGridColumn, type SortingState } from '@watchpoint/ui';
import { Star } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { inputClass } from '../auth/styles.ts';
import { dragsDevice } from '../shared/dragDevice.ts';
import { useErrorText } from '../shared/errors.ts';
import { deviceTitle, useTypeName, type DeviceRow } from '../shared/names.ts';
import { useDeviceList, useLocations, useServers, type DeviceListQuery } from '../shared/queries.ts';
import { useNow, useSiteTime } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { toBadgeState } from '../shared/states.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useSelection } from '../shell/selection.tsx';
import { useTabs } from '../shell/tabs.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { useFavourites } from './favourites.tsx';

const stateFilters = ['alarm', 'fault', 'warning', 'offline'] as const;
const sortFields: Record<string, string> = { name: 'name', type: 'type', location: 'location' };

/** Live state of one row; mounted only for rows the grid renders, so only those are subscribed. */
function StateCell(props: { id: string }) {
  const state = useDeviceState(props.id);
  return <StateBadge state={toBadgeState(state?.overall)} />;
}

function PrimaryValueCell(props: { id: string }) {
  const { culture } = useCulture();
  const state = useDeviceState(props.id);
  const liveStale = useLiveStale();
  if (state === undefined) {
    return null;
  }
  const path = Object.keys(state.properties).sort()[0];
  const property = path === undefined ? undefined : state.properties[path];
  if (path === undefined || property?.value === null || property === undefined) {
    return null;
  }
  return (
    <PropertyValue
      value={formatWpValue(property.value, undefined, culture)}
      isStale={liveStale || state.effectiveQuality(path) === 'stale'}
    />
  );
}

function LastChangeCell(props: { id: string }) {
  const { culture } = useCulture();
  const state = useDeviceState(props.id);
  const when = useSiteTime();
  const now = useNow(10_000);
  if (state === undefined || state.updatedAt === '') {
    return null;
  }
  const seconds = Math.round(Math.min(new Date(state.updatedAt).getTime() - now, 0) / 1000);
  const formatter = new Intl.RelativeTimeFormat(culture, { numeric: 'auto' });
  const relative =
    Math.abs(seconds) < 60
      ? formatter.format(seconds, 'second')
      : Math.abs(seconds) < 3600
        ? formatter.format(Math.round(seconds / 60), 'minute')
        : Math.abs(seconds) < 86_400
          ? formatter.format(Math.round(seconds / 3600), 'hour')
          : formatter.format(Math.round(seconds / 86_400), 'day');
  return <span title={when(state.updatedAt)}>{relative}</span>;
}

/** The device list of the selected scope (spec UIO §5.2). */
export function DeviceList(props: { scope: Pick<DeviceListQuery, 'location' | 'server' | 'parent'> }) {
  const t = useT('app');
  const { culture } = useCulture();
  const typeName = useTypeName();
  const { navigate } = useTabs();
  const { select } = useSelection();
  const favourites = useFavourites();
  const locations = useLocations();
  const servers = useServers();
  const [text, setText] = useState('');
  const [debounced, setDebounced] = useState('');
  const [category, setCategory] = useState('');
  const [type, setType] = useState('');
  const [tag, setTag] = useState('');
  const [maintenance, setMaintenance] = useState(false);
  const [disabled, setDisabled] = useState(false);
  const [states, setStates] = useState<string[]>([]);
  const [sort, setSort] = useState('');

  useEffect(() => {
    const timer = setTimeout(() => {
      setDebounced(text);
    }, 250);
    return () => {
      clearTimeout(timer);
    };
  }, [text]);

  const query: DeviceListQuery = {
    ...props.scope,
    ...(debounced ? { text: debounced } : {}),
    ...(category ? { category } : {}),
    ...(type ? { type } : {}),
    ...(tag ? { tag } : {}),
    ...(maintenance ? { maintenance: true } : {}),
    ...(disabled ? { enabled: false } : {}),
    ...(sort ? { sort } : {}),
  };
  const list = useDeviceList(query);
  const liveStale = useLiveStale();
  const outdated = liveStale || list.outdated || locations.outdated || servers.outdated;
  const errorText = useErrorText();
  const loaded = useMemo(() => list.data?.pages.flatMap((page) => page.items) ?? [], [list.data]);

  // The state filter needs the state of every loaded row; without it only rendered rows subscribe.
  const filterIds = useMemo(() => (states.length > 0 ? loaded.map((d) => d.id) : []), [states, loaded]);
  const filterStates = useDeviceStates(filterIds);
  const rows =
    states.length === 0 ? loaded : loaded.filter((d) => states.includes(filterStates.get(d.id)?.overall ?? ''));

  const locationLabels = useMemo(() => {
    const byId = new Map((locations.data?.items ?? []).map((l) => [l.id, l]));
    return (id: string) => {
      const names: string[] = [];
      for (
        let node = byId.get(id);
        node !== undefined;
        node = node.parentId === null ? undefined : byId.get(node.parentId)
      ) {
        names.unshift(displayName(node, culture));
      }
      return { short: names.slice(-2).join(' / '), full: names.join(' / ') };
    };
  }, [locations.data, culture]);
  const serverNames = useMemo(
    () => new Map((servers.data?.items ?? []).map((s) => [s.id, deviceTitle(s, culture)])),
    [servers.data, culture],
  );

  const columns = useMemo<DataGridColumn<DeviceRow>[]>(
    () => [
      {
        id: 'favourite',
        header: () => <span className="sr-only">{t('deviceList.favourite')}</span>,
        enableSorting: false,
        size: 40,
        cell: ({ row }) => {
          const device = row.original;
          const on = favourites.has(device.id);
          return (
            <button
              type="button"
              aria-pressed={on}
              aria-label={t(on ? 'deviceList.removeFavourite' : 'deviceList.addFavourite', {
                name: deviceTitle(device, culture),
              })}
              onClick={() => {
                favourites.toggle({ id: device.id, label: deviceTitle(device, culture) });
              }}
            >
              <Star size={14} className={on ? 'fill-current' : ''} />
            </button>
          );
        },
      },
      {
        id: 'state',
        header: t('deviceList.state'),
        enableSorting: false,
        cell: ({ row }) => <StateCell id={row.original.id} />,
      },
      {
        id: 'name',
        header: t('deviceList.name'),
        accessorFn: (device) => deviceTitle(device, culture),
        cell: ({ row }) => (
          <span data-device-id={row.original.id} {...dragsDevice(row.original.id)}>
            <TabLink to={`/devices/${row.original.id}`} className="hover:underline">
              {deviceTitle(row.original, culture)}
            </TabLink>
          </span>
        ),
      },
      { id: 'type', header: t('deviceList.type'), accessorFn: (device) => typeName(device.type.id) },
      {
        id: 'location',
        header: t('deviceList.location'),
        accessorFn: (device) => locationLabels(device.locationId).short,
        cell: ({ row }) => (
          <span title={locationLabels(row.original.locationId).full}>
            {locationLabels(row.original.locationId).short}
          </span>
        ),
      },
      {
        id: 'server',
        header: t('deviceList.server'),
        enableSorting: false,
        cell: ({ row }) => serverNames.get(row.original.serverId) ?? '',
      },
      {
        id: 'primary',
        header: t('deviceList.primaryValue'),
        enableSorting: false,
        cell: ({ row }) => <PrimaryValueCell id={row.original.id} />,
      },
      {
        id: 'changed',
        header: t('deviceList.lastChange'),
        enableSorting: false,
        cell: ({ row }) => <LastChangeCell id={row.original.id} />,
      },
    ],
    [t, culture, typeName, favourites, locationLabels, serverNames],
  );

  const onSorting = (sorting: SortingState) => {
    const first = sorting[0];
    const field = first === undefined ? undefined : sortFields[first.id];
    setSort(first === undefined || field === undefined ? '' : `${first.desc ? '-' : ''}${field}`);
  };

  const label = (name: string) => <span className="text-xs text-wp-text-muted">{name}</span>;
  return (
    <section aria-label={t('deviceList.title')} className="flex h-full flex-col gap-2">
      <div className="flex flex-wrap items-end gap-3">
        <label className="flex flex-col">
          {label(t('deviceList.filters.text'))}
          <input
            type="search"
            className={inputClass}
            value={text}
            onChange={(e) => {
              setText(e.target.value);
            }}
          />
        </label>
        <label className="flex flex-col">
          {label(t('deviceList.filters.category'))}
          <input
            className={inputClass}
            value={category}
            onChange={(e) => {
              setCategory(e.target.value);
            }}
          />
        </label>
        <label className="flex flex-col">
          {label(t('deviceList.filters.type'))}
          <input
            className={inputClass}
            value={type}
            onChange={(e) => {
              setType(e.target.value);
            }}
          />
        </label>
        <label className="flex flex-col">
          {label(t('deviceList.filters.tag'))}
          <input
            className={inputClass}
            value={tag}
            onChange={(e) => {
              setTag(e.target.value);
            }}
          />
        </label>
        <fieldset className="flex gap-2">
          <legend className="text-xs text-wp-text-muted">{t('deviceList.filters.state')}</legend>
          {stateFilters.map((state) => (
            <label key={state} className="flex items-center gap-1 text-sm">
              <input
                type="checkbox"
                checked={states.includes(state)}
                onChange={(e) => {
                  setStates((current) => (e.target.checked ? [...current, state] : current.filter((s) => s !== state)));
                }}
              />
              {t(`deviceList.filters.states.${state}`)}
            </label>
          ))}
        </fieldset>
        <label className="flex items-center gap-1 text-sm">
          <input
            type="checkbox"
            checked={maintenance}
            onChange={(e) => {
              setMaintenance(e.target.checked);
            }}
          />
          {t('deviceList.filters.maintenance')}
        </label>
        <label className="flex items-center gap-1 text-sm">
          <input
            type="checkbox"
            checked={disabled}
            onChange={(e) => {
              setDisabled(e.target.checked);
            }}
          />
          {t('deviceList.filters.disabled')}
        </label>
      </div>
      {outdated ? <StaleNote /> : null}
      {list.error !== null ? (
        <ErrorView
          title={errorText(list.error).title}
          {...(list.error.traceId ? { traceId: list.error.traceId } : {})}
        />
      ) : (
        <div
          role="presentation"
          className="min-h-0 flex-1"
          onDoubleClick={(event) => {
            const id = (event.target as HTMLElement).closest('tr')?.querySelector<HTMLElement>('[data-device-id]')
              ?.dataset['deviceId'];
            if (id !== undefined) {
              navigate(`/devices/${id}`);
            }
          }}
        >
          <DataGrid
            data={rows}
            columns={columns}
            isLoading={list.isFetching}
            hasNextPage={list.hasNextPage}
            onFetchNextPage={() => {
              void list.fetchNextPage();
            }}
            onSortingChange={onSorting}
            onRowSelectionChange={(selected) => {
              const last = selected.at(-1);
              if (last !== undefined) {
                select(last.id);
              }
            }}
            getRowId={(device) => device.id}
          />
        </div>
      )}
    </section>
  );
}
