import type { MouseEvent, ReactNode } from 'react';
import { useTabs } from './tabs.tsx';

/** A link that opens in the active tab, or in a new tab with Ctrl/Cmd-click or middle-click (spec UIO §4.2). */
export function TabLink(props: { to: string; className?: string; children: ReactNode; 'aria-label'?: string }) {
  const { navigate, openInNewTab } = useTabs();
  const onClick = (event: MouseEvent) => {
    event.preventDefault();
    if (event.ctrlKey || event.metaKey) {
      openInNewTab(props.to);
    } else {
      navigate(props.to);
    }
  };
  const onAuxClick = (event: MouseEvent) => {
    if (event.button === 1) {
      event.preventDefault();
      openInNewTab(props.to);
    }
  };
  return (
    <a
      href={props.to}
      className={props.className}
      onClick={onClick}
      onAuxClick={onAuxClick}
      {...(props['aria-label'] ? { 'aria-label': props['aria-label'] } : {})}
    >
      {props.children}
    </a>
  );
}
