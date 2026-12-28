import { useT } from '@watchpoint/i18n';
import { Columns2, Grid2x2, Square } from 'lucide-react';
import { useOperation } from '../app/context.tsx';
import { TabTitle } from './TabBar.tsx';
import { PanelTabs, TabView, useTabs } from './tabs.tsx';

const choices = [
  { count: 1, Icon: Square },
  { count: 2, Icon: Columns2 },
  { count: 4, Icon: Grid2x2 },
] as const;

/** 1, 2 or 4 tabs on screen: for a browser, which has a single window; the desktop opens more windows (WEB §5). */
export function SplitButtons() {
  const t = useT('app');
  const { platform } = useOperation();
  const { panels, split } = useTabs();
  if (platform.kind !== 'web') {
    return null;
  }
  return (
    <div role="group" aria-label={t('shell.split.label')} className="flex shrink-0">
      {choices.map(({ count, Icon }) => (
        <button
          key={count}
          type="button"
          aria-label={t(`shell.split.${count}`)}
          title={t(`shell.split.${count}`)}
          aria-pressed={panels.length === count}
          className="rounded p-1 text-wp-text hover:bg-wp-surface-raised focus:outline-none focus:ring-2 focus:ring-wp-accent aria-pressed:bg-wp-surface-raised"
          onClick={() => {
            split(count);
          }}
        >
          <Icon size={16} aria-hidden="true" />
        </button>
      ))}
    </div>
  );
}

/** The tabs on screen side by side, each under its title. What is used last is the active one. */
export function Panels() {
  const { tabs, panels, activeId, activate } = useTabs();
  return (
    <div
      data-testid="panels"
      className="grid min-h-0 flex-1 auto-rows-[minmax(14rem,1fr)] grid-cols-1 gap-2 overflow-y-auto md:grid-cols-2"
    >
      {panels.map((id) => {
        const tab = tabs.find((candidate) => candidate.id === id);
        const active = id === activeId;
        const use = () => {
          if (!active) {
            activate(id);
          }
        };
        return (
          <section
            key={id}
            data-testid="panel"
            data-active={active}
            className={`flex min-h-0 min-w-0 flex-col rounded border ${active ? 'border-wp-accent' : 'border-wp-border'}`}
            onPointerDownCapture={use}
            onFocusCapture={use}
          >
            <h2 className="truncate border-b border-wp-border px-2 py-0.5 text-xs text-wp-text-muted">
              <TabTitle path={tab?.entries[tab.index] ?? ''} />
            </h2>
            <div className="min-h-0 flex-1 overflow-auto p-2">
              <PanelTabs id={id}>
                <TabView />
              </PanelTabs>
            </div>
          </section>
        );
      })}
    </div>
  );
}
