import { useT } from '@watchpoint/i18n';
import { AppShell, cn, ConnectionBanner, IconButton } from '@watchpoint/ui';
import { Wifi, WifiOff, X } from 'lucide-react';
import { Fragment, useCallback, useEffect, useMemo, useState, type ReactNode } from 'react';
import { useLocation } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { SessionGuard } from '../auth/SessionGuard.tsx';
import { useSession } from '../auth/useSession.ts';
import { AddressOfTab, readAddressState } from './address.tsx';
import { Panels } from './Panels.tsx';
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
import { PopupArea } from './PopupArea.tsx';
import { PopupsProvider } from './popups.tsx';
import { ReaderTimeZone } from './ReaderTimeZone.tsx';

/** Whose site it is, and the search. */
function Brand() {
  const t = useT('app');
  const site = useSiteInfo();
  return (
    <>
      <span className="min-w-0 truncate px-1 text-base font-bold max-md:hidden">
        {site.data?.siteName ?? t('shell.product')}
      </span>
      <GlobalSearch />
    </>
  );
}

/** Whether what is on the screen is current: quiet while it is, in the colour of an alarm when not. */
function LiveStatus() {
  const t = useT('app');
  const { status } = useLiveStatus();
  const text = t(`shell.live.${status}`);
  const connected = status === 'connected';
  const Icon = connected ? Wifi : WifiOff;
  return (
    <span
      role="img"
      aria-label={text}
      data-status={status}
      title={text}
      className={cn(
        'flex shrink-0 items-center gap-2 px-1 text-sm',
        connected ? 'text-wp-text-muted' : 'font-semibold text-wp-state-fault-fg',
      )}
    >
      <Icon className="size-4" aria-hidden="true" />
      <span className={connected ? 'max-2xl:hidden' : undefined}>{text}</span>
    </span>
  );
}

function Header({ licence }: { licence: string | undefined }) {
  const { extensions } = useOperation();
  return (
    <div className="flex w-full flex-wrap items-center justify-end gap-2">
      <LiveStatus />
      <LicenceBanner code={licence} placement="top" />
      <span className="flex-1" />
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

/** A phone: everything works, but there is little room (WEB §5). */
function SmallScreenNotice() {
  const t = useT('app');
  const { platform } = useOperation();
  const [closed, setClosed] = useState(false);
  if (platform.kind !== 'web' || closed) {
    return null;
  }
  return (
    <div
      role="note"
      data-testid="small-screen"
      className="flex items-center gap-2 bg-wp-surface-raised px-4 py-1 text-xs text-wp-text md:hidden"
    >
      <span className="flex-1">{t('shell.smallScreen')}</span>
      <IconButton
        label={t('shell.closeNotice')}
        variant="quiet"
        size="sm"
        onClick={() => {
          setClosed(true);
        }}
      >
        <X aria-hidden="true" />
      </IconButton>
    </div>
  );
}

function Banner() {
  const t = useT('app');
  const { status, lastUpdateAt, tooMany, slow } = useLiveStatus();
  const timeZone = useSiteTimeZone();
  return (
    <ConnectionBanner
      status={status}
      timeZone={timeZone}
      {...(tooMany === true ? { message: t('connection.tooMany') } : {})}
      {...(slow === true && status === 'connected' ? { message: t('connection.slow') } : {})}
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
        <p className="p-4 text-sm text-wp-text-muted">{t('shell.noSelection')}</p>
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
    <div className="flex h-screen flex-col text-wp-text [background:var(--wp-ground)]" data-testid="panel-frame">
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
  const { side, panels } = useTabs();
  const bottom = extensions.find((extension) => extension.bottomPanel !== undefined)?.bottomPanel;
  const shown = side === operationSide ? undefined : extensions.find((e) => e.side?.id === side)?.side;
  const navigator = shown?.navigator;
  const { licence, cluster } = useSystemCodes();
  return (
    <AppShell
      brand={<Brand />}
      header={<Header licence={licence} />}
      navigator={navigator ?? <Navigator />}
      // Only operation selects a device: on another side the panel would stay empty, and its pages need the room.
      {...(shown === undefined ? { contextPanel: <ContextPanel /> } : {})}
      banner={
        <>
          <ClusterBanner code={cluster} />
          <LicenceBanner code={licence} placement="full" />
          <ExtensionBanners />
          <SmallScreenNotice />
        </>
      }
      {...(bottom === undefined ? {} : { bottomPanel: bottom })}
    >
      {/* The page has the room between the tabs and the footer: one that fills its height is never cut, and both stay in sight. */}
      <div className="flex h-full flex-col">
        <Banner />
        <TabBar />
        {panels.length === 1 ? (
          <div data-testid="page" className="-mx-3 min-h-40 flex-1 overflow-y-auto px-3">
            <TabView />
          </div>
        ) : (
          <Panels />
        )}
        {shown?.footer}
      </div>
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
  const { extensions, platform } = useOperation();
  const userId = useSession()?.user?.id;
  const web = platform.kind === 'web';
  const kept = web ? readAddressState(location.state) : undefined;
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
          <TabsProvider
            initialPath={start}
            onPath={onPath}
            sides={sides}
            saved={kept?.user === userId ? kept?.tabs : undefined}
          >
            {web ? <AddressOfTab /> : null}
            <MyCommandsProvider>
              <PopupsProvider>
                <ExtensionProviders>
                  <ReaderTimeZone />
                  <ExternalNavigation />
                  <Frame />
                  <PopupArea />
                </ExtensionProviders>
              </PopupsProvider>
            </MyCommandsProvider>
          </TabsProvider>
        </SelectionProvider>
      </FavouritesProvider>
    </SessionGuard>
  );
}
