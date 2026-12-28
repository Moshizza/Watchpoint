import { useCulture, useT } from '@watchpoint/i18n';
import { displayName } from '@watchpoint/model';
import { ArrowLeft, ArrowRight, Plus, X } from 'lucide-react';
import { deviceTitle } from '../shared/names.ts';
import { useDevice, useLocations } from '../shared/queries.ts';
import { useOperation } from '../app/context.tsx';
import { SplitButtons } from './Panels.tsx';
import { useTabs } from './tabs.tsx';

/** Human title of a tab: the device or location name, else the section. */
export function TabTitle(props: { path: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { extensions } = useOperation();
  const sideTitle = extensions
    .map((extension) => extension.side)
    .find((side) => side !== undefined && (props.path === side.root || props.path.startsWith(`${side.root}/`)))
    ?.tabTitle?.(props.path, t);
  const routeTitle = extensions
    .map((extension) => extension.tabTitle?.(props.path, t))
    .find((title) => title !== undefined);
  const device = /^\/devices\/([^/?]+)/.exec(props.path)?.[1];
  const location = /^\/explore\/locations\/([^/?]+)/.exec(props.path)?.[1];
  const deviceQuery = useDevice(device ?? '');
  const locations = useLocations();
  if (sideTitle !== undefined || routeTitle !== undefined) {
    return <>{sideTitle ?? routeTitle}</>;
  }
  if (device !== undefined) {
    return <>{deviceQuery.data === undefined ? t('tabs.device') : deviceTitle(deviceQuery.data, culture)}</>;
  }
  if (location !== undefined) {
    const found = locations.data?.items.find((l) => l.id === location);
    return <>{found === undefined ? t('tabs.location') : displayName(found, culture)}</>;
  }
  if (props.path.startsWith('/explore/servers/')) {
    return <>{t('tabs.server')}</>;
  }
  return <>{props.path.startsWith('/explore') ? t('tabs.explorer') : props.path}</>;
}

const iconButton =
  'rounded p-1 text-wp-text hover:bg-wp-surface-raised disabled:opacity-40 focus:outline-none focus:ring-2 focus:ring-wp-accent';

/** Tab strip with per-tab back/forward (spec UIO §4.2). */
export function TabBar() {
  const t = useT('app');
  const { tabs, activeId, activate, close, back, forward, canGoBack, canGoForward, openInNewTab } = useTabs();
  return (
    <div className="mb-2 flex items-center gap-1 border-b border-wp-border pb-1">
      <button type="button" className={iconButton} aria-label={t('shell.back')} disabled={!canGoBack} onClick={back}>
        <ArrowLeft size={16} className="rtl:rotate-180" />
      </button>
      <button
        type="button"
        className={iconButton}
        aria-label={t('shell.forward')}
        disabled={!canGoForward}
        onClick={forward}
      >
        <ArrowRight size={16} className="rtl:rotate-180" />
      </button>
      <div role="tablist" aria-label={t('shell.tabs')} className="flex min-w-0 flex-1 gap-1 overflow-x-auto">
        {tabs.map((tab) => {
          const selected = tab.id === activeId;
          return (
            <div
              key={tab.id}
              className={`flex items-center gap-1 rounded-t px-2 py-1 text-sm ${selected ? 'bg-wp-surface-raised' : ''}`}
            >
              <button
                type="button"
                role="tab"
                aria-selected={selected}
                className="max-w-48 truncate focus:outline-none focus:ring-2 focus:ring-wp-accent"
                onClick={() => {
                  activate(tab.id);
                }}
              >
                <TabTitle path={tab.entries[tab.index] ?? ''} />
              </button>
              {tabs.length > 1 && (
                <button
                  type="button"
                  className={iconButton}
                  aria-label={t('shell.closeTab')}
                  onClick={() => {
                    close(tab.id);
                  }}
                >
                  <X size={12} />
                </button>
              )}
            </div>
          );
        })}
      </div>
      <button
        type="button"
        className={iconButton}
        aria-label={t('shell.newTab')}
        onClick={() => {
          openInNewTab('/explore');
        }}
      >
        <Plus size={16} />
      </button>
      <SplitButtons />
    </div>
  );
}
