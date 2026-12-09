import { useT } from '@watchpoint/i18n';
import { AppShell, ConnectionBanner } from '@watchpoint/ui';
import { Circle } from 'lucide-react';
import { useCallback, type ReactNode } from 'react';
import { useLocation } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { SessionGuard } from '../auth/SessionGuard.tsx';
import { usePreferences } from '../shared/preferences.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { DeviceSummaryCard } from '../device/DeviceSummaryCard.tsx';
import { MyCommandsProvider } from '../commands/MyCommands.tsx';
import { SelectionProvider, useSelection } from './selection.tsx';
import { FavouritesProvider } from '../explorer/favourites.tsx';
import { Navigator } from '../explorer/Navigator.tsx';
import { GlobalSearch } from './GlobalSearch.tsx';
import { TabBar } from './TabBar.tsx';
import { TabView, TabsProvider } from './tabs.tsx';
import { UserMenu } from './UserMenu.tsx';
import { useLiveStatus } from './useLiveStatus.ts';

function Header() {
  const t = useT('app');
  const site = useSiteInfo();
  const { status } = useLiveStatus();
  return (
    <div className="flex w-full items-center gap-4">
      <span className="font-semibold">{site.data?.siteName ?? t('shell.product')}</span>
      <div className="flex flex-1 justify-center">
        <GlobalSearch />
      </div>
      <span role="img" aria-label={t(`shell.live.${status}`)} data-status={status} title={t(`shell.live.${status}`)}>
        <Circle size={12} className={status === 'connected' ? 'fill-wp-state-normal-fg' : 'fill-wp-state-alarm-fg'} />
      </span>
      <UserMenu />
    </div>
  );
}

function Banner() {
  const { status, lastUpdateAt } = useLiveStatus();
  return (
    <ConnectionBanner
      status={status}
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

function Frame() {
  const { extensions } = useOperation();
  const bottom = extensions.find((extension) => extension.bottomPanel !== undefined)?.bottomPanel;
  return (
    <AppShell
      header={<Header />}
      navigator={<Navigator />}
      contextPanel={<ContextPanel />}
      {...(bottom === undefined ? {} : { bottomPanel: bottom })}
    >
      <Banner />
      <TabBar />
      <TabView />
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
          <TabsProvider initialPath={start} onPath={onPath}>
            <MyCommandsProvider>
              <ExtensionProviders>
                <Frame />
              </ExtensionProviders>
            </MyCommandsProvider>
          </TabsProvider>
        </SelectionProvider>
      </FavouritesProvider>
    </SessionGuard>
  );
}
