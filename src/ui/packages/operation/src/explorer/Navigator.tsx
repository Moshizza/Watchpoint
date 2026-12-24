import { useApiClient } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { displayName, localize, worstState } from '@watchpoint/model';
import { StateDot } from '@watchpoint/ui';
import { useAggregates } from '@watchpoint/live';
import { useMemo, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import type { JournalLink } from '../app/extensions.ts';
import { usePermissions } from '../permissions/permissions.ts';
import { usePreferences } from '../shared/preferences.ts';
import { deviceTitle } from '../shared/names.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { fetchDevices, useConnections, useLocations, useServers } from '../shared/queries.ts';
import { toBadgeState } from '../shared/states.ts';
import { useTabs } from '../shell/tabs.tsx';
import { useFavourites } from './favourites.tsx';
import { NavTree, type NavNode } from './NavTree.tsx';

type NavigatorTab = 'locations' | 'servers' | 'favourites';
const tabs: NavigatorTab[] = ['locations', 'servers', 'favourites'];

function CountBadge(props: { counts: { byState: Readonly<Record<string, number>> } | undefined }) {
  const t = useT('common');
  if (props.counts === undefined) {
    return null;
  }
  const present = Object.entries(props.counts.byState).filter(([, count]) => count > 0);
  const worst = toBadgeState(worstState(present.map(([state]) => state)));
  const flagged = ['alarm', 'fault', 'warning'].flatMap((state) => {
    const count = props.counts?.byState[state] ?? 0;
    return count > 0 ? [`${t(`states.${state}`)} ${count}`] : [];
  });
  return (
    <span className="flex items-center gap-1 text-xs text-wp-text-muted" data-testid="aggregate" data-state={worst}>
      <StateDot state={worst} />
      {flagged.length > 0 && <span>{flagged.join(' · ')}</span>}
    </span>
  );
}

function LocationsTree(props: { selectedId: string | undefined; onSelect(path: string): void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const locations = useLocations();
  const [visible, setVisible] = useState<readonly NavNode[]>([]);
  const counts = useAggregates(useMemo(() => visible.map((node) => ({ kind: 'location', id: node.id })), [visible]));

  const nodes = useMemo(() => {
    const items = locations.data?.items ?? [];
    const children = new Map<string | null, typeof items>();
    for (const item of items) {
      children.set(item.parentId, [...(children.get(item.parentId) ?? []), item]);
    }
    const build = (parentId: string | null): NavNode[] =>
      (children.get(parentId) ?? [])
        .map((item) => ({ item, label: displayName(item, culture) }))
        .sort((a, b) => a.item.sortOrder - b.item.sortOrder || a.label.localeCompare(b.label, culture))
        .map(({ item, label }) => {
          const sub = build(item.id);
          return { id: item.id, label, kind: 'location', hasChildren: sub.length > 0, children: sub };
        });
    return build(null);
  }, [locations.data, culture]);

  return (
    <>
      {locations.outdated ? <StaleNote /> : null}
      <NavTree
        label={t('navigator.locations')}
        nodes={nodes}
        selectedId={props.selectedId}
        onSelect={(node) => {
          props.onSelect(`/explore/locations/${node.id}`);
        }}
        onVisible={setVisible}
        renderBadge={(node) => <CountBadge counts={counts.get(`location:${node.id.toLowerCase()}`)} />}
      />
    </>
  );
}

function ServersTree(props: { selectedId: string | undefined; onSelect(path: string): void }) {
  const t = useT('app');
  const api = useApiClient();
  const { culture } = useCulture();
  const servers = useServers();
  const connections = useConnections();

  const nodes = useMemo<NavNode[]>(() => {
    const names = new Map(
      (connections.data?.items ?? []).map((c) => [
        c.id,
        typeof c.name === 'string' ? c.name : c.name === null ? c.id : localize(c.name, culture),
      ]),
    );
    const groups = new Map<string, NavNode[]>();
    for (const server of servers.data?.items ?? []) {
      groups.set(server.connectionId, [
        ...(groups.get(server.connectionId) ?? []),
        { id: `srv:${server.id}`, label: deviceTitle(server, culture), kind: 'server', hasChildren: true },
      ]);
    }
    return [...groups].map(([connectionId, children]) => ({
      id: `conn:${connectionId}`,
      label: names.get(connectionId) ?? t('navigator.connection'),
      kind: 'connection',
      hasChildren: true,
      children,
    }));
  }, [servers.data, connections.data, culture, t]);

  const load = async (node: NavNode): Promise<NavNode[]> => {
    const rawId = node.id.slice(node.id.indexOf(':') + 1);
    const page = await fetchDevices(api, node.kind === 'server' ? { server: rawId, roots: true } : { parent: rawId }, {
      limit: '200',
    });
    return page.items.map((device) => ({
      id: `dev:${device.id}`,
      label: deviceTitle(device, culture),
      kind: 'device',
      hasChildren: true,
    }));
  };

  return (
    <>
      {servers.outdated || connections.outdated ? <StaleNote /> : null}
      <NavTree
        label={t('navigator.servers')}
        nodes={nodes}
        selectedId={props.selectedId === undefined ? undefined : `srv:${props.selectedId}`}
        loadChildren={load}
        onSelect={(node) => {
          const rawId = node.id.slice(node.id.indexOf(':') + 1);
          if (node.kind === 'server') {
            props.onSelect(`/explore/servers/${rawId}`);
          } else if (node.kind === 'device') {
            props.onSelect(`/devices/${rawId}`);
          }
        }}
      />
    </>
  );
}

function FavouritesList(props: { onSelect(path: string): void }) {
  const t = useT('app');
  const { items } = useFavourites();
  if (items.length === 0) {
    return <p className="p-2 text-sm text-wp-text-muted">{t('navigator.noFavourites')}</p>;
  }
  return (
    <ul aria-label={t('navigator.favourites')} className="text-sm">
      {items.map((favourite) => (
        <li key={favourite.id}>
          <button
            type="button"
            className="w-full truncate rounded px-2 py-1 text-start hover:bg-wp-surface-raised"
            onClick={() => {
              props.onSelect(`/devices/${favourite.id}`);
            }}
          >
            {favourite.label}
          </button>
        </li>
      ))}
    </ul>
  );
}

/** The *Journals* section at the end of the navigator: one entry per journal the caller may see (spec UIO §5.1). */
function Journals(props: { entries: readonly JournalLink[]; currentPath: string; onSelect(path: string): void }) {
  const t = useT('app');
  const { codes } = usePermissions();
  const links = props.entries.filter((link) => link.permitted(codes));
  if (links.length === 0) {
    return null;
  }
  return (
    <div role="group" aria-label={t('navigator.journals')} className="mt-2 border-t border-wp-border pt-2 text-sm">
      <p className="px-2 text-xs text-wp-text-muted">{t('navigator.journals')}</p>
      {links.map((link) => (
        <button
          key={link.id}
          type="button"
          aria-current={props.currentPath === link.path ? 'page' : undefined}
          className="block w-full rounded px-2 py-1 text-start hover:bg-wp-surface-raised aria-[current=page]:bg-wp-surface-raised"
          onClick={() => {
            props.onSelect(link.path);
          }}
        >
          {t(link.labelKey)}
        </button>
      ))}
    </div>
  );
}

/** Navigator: Locations, Servers and Favourites, then the journals (spec UIO §5.1). */
export function Navigator() {
  const t = useT('app');
  const prefs = usePreferences();
  const { currentPath, navigate } = useTabs();
  const [tab, setTab] = useState<NavigatorTab>(() => prefs.read<NavigatorTab>('navigatorTab', 'locations'));
  const match = /^\/explore\/(locations|servers)\/([^/?]+)/.exec(currentPath);
  const selectedId = match?.[2];
  const { extensions } = useOperation();
  const journals = extensions.flatMap((extension) => extension.journals ?? []);

  return (
    <nav aria-label={t('shell.navigator')} className="flex min-h-0 flex-1 flex-col p-2">
      <div role="group" aria-label={t('navigator.tabs')} className="mb-2 flex gap-1">
        {tabs.map((name) => (
          <button
            key={name}
            type="button"
            aria-pressed={tab === name}
            className={`rounded px-2 py-1 text-sm ${tab === name ? 'bg-wp-surface-raised font-medium' : ''}`}
            onClick={() => {
              setTab(name);
              prefs.write('navigatorTab', name);
            }}
          >
            {t(`navigator.${name}`)}
          </button>
        ))}
      </div>
      <div className="min-h-0 flex-1 overflow-y-auto">
        {tab === 'locations' && (
          <LocationsTree selectedId={match?.[1] === 'locations' ? selectedId : undefined} onSelect={navigate} />
        )}
        {tab === 'servers' && (
          <ServersTree selectedId={match?.[1] === 'servers' ? selectedId : undefined} onSelect={navigate} />
        )}
        {tab === 'favourites' && <FavouritesList onSelect={navigate} />}
      </div>
      {journals.length > 0 && <Journals entries={journals} currentPath={currentPath} onSelect={navigate} />}
    </nav>
  );
}
