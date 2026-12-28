import { useCulture, useT } from '@watchpoint/i18n';
import { PanelLeft, PanelRight } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { cn } from '../utils.ts';

export interface AppShellProps {
  header?: ReactNode;
  /** Strips under the header, across the whole width; they take space only while they show something. */
  banner?: ReactNode;
  navigator?: ReactNode;
  children: ReactNode;
  contextPanel?: ReactNode;
  bottomPanel?: ReactNode;
  className?: string;
}

/** On a narrow window the side panels lie over the content, one at a time, and only when asked for. */
const drawer = 'max-lg:absolute max-lg:inset-y-0 max-lg:z-20 max-lg:max-w-[85vw] max-lg:shadow-xl';

const sideButton =
  'shrink-0 rounded p-1 text-wp-text hover:bg-wp-surface-raised focus:outline-none focus:ring-2 focus:ring-wp-accent aria-expanded:bg-wp-surface-raised lg:hidden';

export function AppShell({ header, banner, navigator, children, contextPanel, bottomPanel, className }: AppShellProps) {
  const { dir } = useCulture();
  const t = useT('app');
  const [open, setOpen] = useState<'navigator' | 'context'>();
  const toggle = (side: 'navigator' | 'context') => () => {
    setOpen((now) => (now === side ? undefined : side));
  };

  return (
    <div
      dir={dir}
      data-testid="app-shell"
      className={cn('flex flex-col h-screen w-screen overflow-hidden bg-wp-bg text-wp-text', className)}
    >
      {header && (
        <header
          data-testid="app-shell-header"
          className="h-14 border-b border-wp-border bg-wp-surface flex items-center gap-2 px-4 shrink-0"
        >
          {navigator && (
            <button
              type="button"
              className={sideButton}
              aria-label={t('shell.toggleNavigator')}
              aria-expanded={open === 'navigator'}
              onClick={toggle('navigator')}
            >
              <PanelLeft size={18} aria-hidden="true" className="rtl:rotate-180" />
            </button>
          )}
          <div className="min-w-0 flex-1">{header}</div>
          {contextPanel && (
            <button
              type="button"
              className={sideButton}
              aria-label={t('shell.toggleContext')}
              aria-expanded={open === 'context'}
              onClick={toggle('context')}
            >
              <PanelRight size={18} aria-hidden="true" className="rtl:rotate-180" />
            </button>
          )}
        </header>
      )}

      {banner}

      <div className="relative flex flex-1 min-h-0 overflow-hidden">
        {navigator && (
          <aside
            data-testid="app-shell-navigator"
            aria-label={t('nav.devices')}
            className={cn(
              'w-64 border-e border-wp-border bg-wp-surface flex flex-col shrink-0 overflow-y-auto max-lg:start-0',
              drawer,
              open !== 'navigator' && 'max-lg:hidden',
            )}
          >
            {navigator}
          </aside>
        )}

        <main data-testid="app-shell-main" className="flex-1 flex flex-col min-w-0 overflow-hidden bg-wp-bg">
          {/* The content scrolls on its own, so a long list never pushes the docked bottom panel out of view. */}
          <div data-testid="app-shell-content" className="min-h-0 flex-1 overflow-y-auto p-4">
            {children}
          </div>
          {bottomPanel && (
            <div
              data-testid="app-shell-bottom-panel"
              className="border-t border-wp-border bg-wp-surface h-2/5 min-h-[160px] overflow-y-auto p-2 shrink-0"
            >
              {bottomPanel}
            </div>
          )}
        </main>

        {contextPanel && (
          <aside
            data-testid="app-shell-context-panel"
            aria-label={t('nav.settings')}
            className={cn(
              'w-80 border-s border-wp-border bg-wp-surface flex flex-col shrink-0 overflow-y-auto max-lg:end-0',
              drawer,
              open !== 'context' && 'max-lg:hidden',
            )}
          >
            {contextPanel}
          </aside>
        )}
      </div>
    </div>
  );
}
