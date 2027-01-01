import { useCulture, useT } from '@watchpoint/i18n';
import { displayName } from '@watchpoint/model';
import { cn, focusRing, IconButton } from '@watchpoint/ui';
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

/** Tab strip with per-tab back/forward (spec UIO §4.2). */
export function TabBar() {
  const t = useT('app');
  const { tabs, activeId, activate, close, back, forward, canGoBack, canGoForward, openInNewTab } = useTabs();
  return (
    <div className="mb-2 flex shrink-0 items-center gap-1">
      <IconButton label={t('shell.back')} variant="quiet" size="sm" disabled={!canGoBack} onClick={back}>
        <ArrowLeft aria-hidden="true" className="rtl:rotate-180" />
      </IconButton>
      <IconButton label={t('shell.forward')} variant="quiet" size="sm" disabled={!canGoForward} onClick={forward}>
        <ArrowRight aria-hidden="true" className="rtl:rotate-180" />
      </IconButton>
      <div role="tablist" aria-label={t('shell.tabs')} className="flex min-w-0 flex-1 gap-1 overflow-x-auto p-1">
        {tabs.map((tab) => {
          const selected = tab.id === activeId;
          return (
            <div
              key={tab.id}
              className={cn(
                'flex shrink-0 items-center rounded-button border border-transparent',
                selected ? 'border-wp-border bg-wp-surface font-semibold' : 'text-wp-text-muted hover:text-wp-text',
              )}
            >
              <button
                type="button"
                role="tab"
                aria-selected={selected}
                className={cn('min-h-8 max-w-48 cursor-pointer truncate rounded-button px-3 text-sm', focusRing)}
                onClick={() => {
                  activate(tab.id);
                }}
              >
                <TabTitle path={tab.entries[tab.index] ?? ''} />
              </button>
              {tabs.length > 1 && (
                <IconButton
                  label={t('shell.closeTab')}
                  variant="quiet"
                  size="sm"
                  onClick={() => {
                    close(tab.id);
                  }}
                >
                  <X aria-hidden="true" />
                </IconButton>
              )}
            </div>
          );
        })}
      </div>
      <IconButton
        label={t('shell.newTab')}
        variant="quiet"
        size="sm"
        onClick={() => {
          openInNewTab('/explore');
        }}
      >
        <Plus aria-hidden="true" />
      </IconButton>
      <SplitButtons />
    </div>
  );
}
