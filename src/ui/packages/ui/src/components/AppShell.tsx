import { useCulture, useT } from '@watchpoint/i18n';
import { PanelLeft, PanelRight } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { cn } from '../utils.ts';
import { IconButton } from './Button.tsx';

export interface AppShellProps {
  /** Above the navigator: whose site it is, and the search. */
  brand?: ReactNode;
  /** The bar above the content. */
  header?: ReactNode;
  /** Strips across the whole width, above everything; they take space only while they show something. */
  banner?: ReactNode;
  navigator?: ReactNode;
  children: ReactNode;
  contextPanel?: ReactNode;
  bottomPanel?: ReactNode;
  className?: string;
}

/** An area of the frame. Its line lies outside it, so that two areas without a gap between them have one line, not two. */
const area = 'rounded-lg ring-1 ring-wp-frame-border shadow';

/**
 * On a narrow window the side panels lie over the content, one at a time, and only when asked for. They are not see-through there, and
 * they leave the bar with the button that opened them free.
 */
const drawer =
  'max-lg:absolute max-lg:top-[calc(3.5rem+2*var(--wp-gap))] max-lg:bottom-(--wp-gap) max-lg:z-20 max-lg:max-w-[85vw] max-lg:rounded-lg ' +
  'max-lg:shadow-xl max-lg:ring-1 max-lg:ring-wp-control';

export function AppShell(props: AppShellProps) {
  const { brand, header, banner, navigator, children, contextPanel, bottomPanel, className } = props;
  const { dir } = useCulture();
  const t = useT('app');
  const [open, setOpen] = useState<'navigator' | 'context'>();
  const toggle = (side: 'navigator' | 'context') => () => {
    setOpen((now) => (now === side ? undefined : side));
  };

  const side = brand !== undefined || navigator !== undefined;
  return (
    <div
      dir={dir}
      data-testid="app-shell"
      className={cn(
        'flex h-screen w-screen flex-col overflow-hidden text-wp-text [background:var(--wp-ground)]',
        className,
      )}
    >
      {banner}

      <div className="relative flex min-h-0 flex-1 flex-col gap-(--wp-gap) p-(--wp-gap) lg:flex-row">
        {/* On a wide window one column; on a narrow one the brand is a bar and the navigator a drawer. */}
        {side && (
          <div className={cn('max-lg:contents lg:flex lg:w-72 lg:shrink-0 lg:flex-col lg:bg-wp-side', area)}>
            <section
              aria-label={t('shell.site')}
              className="flex shrink-0 items-center gap-2 max-lg:h-14 lg:flex-col lg:items-stretch lg:px-3 lg:pt-3"
            >
              {navigator && (
                <IconButton
                  label={t('shell.toggleNavigator')}
                  className="lg:hidden"
                  aria-expanded={open === 'navigator'}
                  onClick={toggle('navigator')}
                >
                  <PanelLeft aria-hidden="true" className="rtl:rotate-180" />
                </IconButton>
              )}
              {brand}
              {contextPanel && (
                <IconButton
                  label={t('shell.toggleContext')}
                  className="ms-auto lg:hidden"
                  aria-expanded={open === 'context'}
                  onClick={toggle('context')}
                >
                  <PanelRight aria-hidden="true" className="rtl:rotate-180" />
                </IconButton>
              )}
            </section>
            {navigator && (
              <aside
                data-testid="app-shell-navigator"
                aria-label={t('nav.devices')}
                className={cn(
                  'flex min-h-0 flex-col overflow-y-auto max-lg:start-(--wp-gap) max-lg:w-72 lg:flex-1',
                  drawer,
                  'max-lg:bg-(--wp-side-over)',
                  open !== 'navigator' && 'max-lg:hidden',
                )}
              >
                {navigator}
              </aside>
            )}
          </div>
        )}

        <div className="flex min-h-0 min-w-0 flex-1 flex-col gap-(--wp-gap)">
          {header && (
            <header
              data-testid="app-shell-header"
              className={cn('flex min-h-14 shrink-0 items-center bg-wp-bar px-3 py-1.5', area)}
            >
              {header}
            </header>
          )}
          <div className="flex min-h-0 flex-1 gap-(--wp-gap)">
            <main data-testid="app-shell-main" className="flex min-w-0 flex-1 flex-col gap-(--wp-gap)">
              {/* The content scrolls on its own, so a long list never pushes the docked bottom panel out of view. */}
              <div data-testid="app-shell-content" className="min-h-0 flex-1 overflow-y-auto px-3 py-2">
                {children}
              </div>
              {bottomPanel && (
                <div
                  data-testid="app-shell-bottom-panel"
                  className={cn('h-2/5 min-h-40 shrink-0 overflow-y-auto bg-wp-list p-3', area)}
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
                  'flex w-80 shrink-0 flex-col overflow-y-auto bg-wp-panel max-lg:end-(--wp-gap)',
                  area,
                  drawer,
                  'max-lg:bg-(--wp-panel-over)',
                  open !== 'context' && 'max-lg:hidden',
                )}
              >
                {contextPanel}
              </aside>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}
