import { useT } from '@watchpoint/i18n';
import { ArrowLeft, ArrowRight, Plus, X } from 'lucide-react';
import { useTabs } from './tabs.tsx';

const iconButton =
  'rounded p-1 text-wp-text hover:bg-wp-surface-raised disabled:opacity-40 focus:outline-none focus:ring-2 focus:ring-wp-accent';

/** Tab strip with per-tab back/forward (spec UIO §4.2). */
export function TabBar() {
  const t = useT('app');
  const { tabs, activeId, activate, close, back, forward, canGoBack, canGoForward, openInNewTab } = useTabs();
  const title = (path: string) => path.replace(/^\//, '') || '/';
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
                {title(tab.entries[tab.index] ?? '')}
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
    </div>
  );
}
