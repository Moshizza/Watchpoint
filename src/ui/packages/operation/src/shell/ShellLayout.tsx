import { useT } from '@watchpoint/i18n';
import { AppShell, ConnectionBanner } from '@watchpoint/ui';
import { Circle } from 'lucide-react';
import { Fragment, useCallback, useEffect, useMemo, type ReactNode } from 'react';
import { useLocation } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { SessionGuard } from '../auth/SessionGuard.tsx';
import { usePreferences } from '../shared/preferences.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { DeviceSummaryCard } from '../device/DeviceSummaryCard.tsx';
import { MyCommandsProvider } from '../commands/MyCommands.tsx';
import { SelectionProvider, useSelection } from './selection.tsx';
import { FavouritesProvider } from '../explorer/favourites.tsx';
import { Navigator } from '../explorer/Navigator.tsx';
import { GlobalSearch } from './GlobalSearch.tsx';
import { TabBar } from './TabBar.tsx';
import { TabView, TabsProvider, operationSide, useTabs, type TabSide } from './tabs.tsx';
import { UserMenu } from './UserMenu.tsx';
import { ClusterBanner, LicenceBanner, useSystemCodes } from './LicenceBanner.tsx';
import { useLiveStatus } from './useLiveStatus.ts';

function Header({ licence }: { licence: string | undefined }) {
  const t = useT('app');
  const { extensions } = useOperation();
  const site = useSiteInfo();
  const { status } = useLiveStatus();
  return (
    <div className="flex w-full items-center gap-4">
      <span className="font-semibold">{site.data?.siteName ?? t('shell.product')}</span>
      <div className="flex flex-1 justify-center">
        <GlobalSearch />
      </div>
      <LicenceBanner code={licence} placement="top" />
      <span role="img" aria-label={t(`shell.live.${status}`)} data-status={status} title={t(`shell.live.${status}`)}>
        <Circle size={12} className={status === 'connected' ? 'fill-wp-state-normal-fg' : 'fill-wp-state-alarm-fg'} />
      </span>
      {extensions.map((extension) =>
        extension.topBar === undefined ? null : <Fragment key={extension.id}>{extension.topBar}</Fragment>,
      )}
      <UserMenu />
    </div>
  );
}

function ExtensionBanners() {
  const { extensions } = useOperation();
  return extensions.map((extension) =>
    extension.banner === undefined ? null : <Fragment key={extension.id}>{extension.banner}</Fragment>,
  );
}

function Banner() {
  const t = useT('app');
  const { status, lastUpdateAt, tooMany } = useLiveStatus();
  const timeZone = useSiteTimeZone();
  return (
    <ConnectionBanner
      status={status}
      timeZone={timeZone}
      {...(tooMany === true ? { message: t('connection.tooMany') } : {})}
      {...(lastUpdateAt === undefined ? {} : { lastUpdateAt: new Date(lastUpdateAt) })}
    />
  );
}

function ContextPanel() {
  const t = useT('app');
  const { deviceId } = useSelection();
  return (
    <div aria-label={t('shell.context')} className="flex-1">
      {deviceId === undefined ? (
        <p className="p-3 text-sm text-wp-text-muted">{t('shell.noSelection')}</p>
      ) : (
        <DeviceSummaryCard id={deviceId} />
      )}
    </div>
  );
}

/** Host navigation requests (a clicked notification) open in the active tab. */
function ExternalNavigation() {
  const { navigation } = useOperation();
  const { navigate } = useTabs();
  useEffect(() => navigation?.subscribe((route) => navigate(route)), [navigation, navigate]);
  return null;
}

/** A secondary window (undocked panel): the route alone, without top bar, navigator or panels. */
function PanelFrame() {
  const { cluster } = useSystemCodes();
  return (
    <div className="flex h-screen flex-col bg-wp-surface text-wp-text" data-testid="panel-frame">
      <ClusterBanner code={cluster} />
      <ExtensionBanners />
      <Banner />
      <div className="min-h-0 flex-1 overflow-auto">
        <TabView />
      </div>
    </div>
  );
}

function Frame() {
  const { layout } = useOperation();
  if (layout === 'panel') {
    return <PanelFrame />;
  }
  return <SideFrame />;
}

/** The full shell: the navigator is the shown side's (operation's explorer, or an extension's side). */
function SideFrame() {
  const { extensions } = useOperation();
  const { side } = useTabs();
  const bottom = extensions.find((extension) => extension.bottomPanel !== undefined)?.bottomPanel;
  const shown = side === operationSide ? undefined : extensions.find((e) => e.side?.id === side)?.side;
  const navigator = shown?.navigator;
  const { licence, cluster } = useSystemCodes();
  return (
    <AppShell
      header={<Header licence={licence} />}
      navigator={navigator ?? <Navigator />}
      contextPanel={<ContextPanel />}
      banner={
        <>
          <ClusterBanner code={cluster} />
          <LicenceBanner code={licence} placement="full" />
          <ExtensionBanners />
        </>
      }
      {...(bottom === undefined ? {} : { bottomPanel: bottom })}
    >
      <Banner />
      <TabBar />
      <TabView />
      {shown?.footer}
    </AppShell>
  );
}

/** The extensions' providers, first extension outermost. */
function ExtensionProviders(props: { children: ReactNode }) {
  const { extensions } = useOperation();
  return (
    <>{extensions.reduceRight<ReactNode>((child, extension) => extension.provider?.(child) ?? child, props.children)}</>
  );
}

/** Top bar, navigator, tabs, context panel and bottom panel (spec UIO §4.2). */
export function ShellLayout() {
  const location = useLocation();
  const prefs = usePreferences();
  const { extensions } = useOperation();
  const sides = useMemo<TabSide[]>(
    () =>
      extensions.flatMap((extension) =>
        extension.side === undefined
          ? []
          : [{ id: extension.side.id, root: extension.side.root, home: extension.side.home }],
      ),
    [extensions],
  );
  const start =
    location.pathname === '/' || location.pathname === '' ? '/explore' : location.pathname + location.search;
  const onPath = useCallback(
    (path: string) => {
      prefs.write('lastRoute', path);
    },
    [prefs],
  );
  return (
    <SessionGuard>
      <FavouritesProvider>
        <SelectionProvider>
          <TabsProvider initialPath={start} onPath={onPath} sides={sides}>
            <MyCommandsProvider>
              <ExtensionProviders>
                <ExternalNavigation />
                <Frame />
              </ExtensionProviders>
            </MyCommandsProvider>
          </TabsProvider>
        </SelectionProvider>
      </FavouritesProvider>
    </SessionGuard>
  );
}
