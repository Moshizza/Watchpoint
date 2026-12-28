import { useEffect, useRef } from 'react';
import { useLocation, useNavigate, useNavigationType } from 'react-router';
import { useSession } from '../auth/useSession.ts';
import { useTabs, type SavedTabs } from './tabs.tsx';

/** What the browser keeps beside an address of its history: whose tabs, and which. */
interface AddressState {
  user: string;
  tabs: SavedTabs;
}

const numbers = (value: unknown): value is number[] =>
  Array.isArray(value) && value.every((item) => typeof item === 'number');

/** Reads the state beside an address; it may be of the sign-in page, or of another version. */
export function readAddressState(state: unknown): AddressState | undefined {
  const { user, tabs } = (state ?? {}) as { user?: unknown; tabs?: Partial<Record<keyof SavedTabs, unknown>> };
  const paths = tabs?.paths;
  return typeof user === 'string' &&
    Array.isArray(paths) &&
    paths.every((path) => typeof path === 'string') &&
    numbers(tabs?.panels) &&
    typeof tabs?.active === 'number'
    ? { user, tabs: { paths, panels: tabs.panels, active: tabs.active } }
    : undefined;
}

/**
 * Web: the address of the page is that of the active tab, so it can be copied and loaded again, and the browser's own back
 * and forward move the active tab instead of leaving the application (WEB §5).
 */
export function AddressOfTab() {
  const location = useLocation();
  const kind = useNavigationType();
  const go = useNavigate();
  const user = useSession()?.user?.id;
  const { tabs, activeId, panels, currentPath, navigate, back, forward } = useTabs();
  const active = tabs.find((tab) => tab.id === activeId);
  const known = useRef<{ key: string; path?: string; tab?: string; index?: number; state?: string }>({
    key: location.key,
  });
  const at = (id: string) => tabs.findIndex((tab) => tab.id === id);
  const state = JSON.stringify({
    user: user ?? '',
    tabs: {
      paths: tabs.map((tab) => tab.entries[tab.index] ?? ''),
      panels: panels.map(at),
      active: at(activeId),
    },
  } satisfies AddressState);

  useEffect(() => {
    const last = known.current;
    const moved = kind === 'POP' && location.key !== last.key;
    last.key = location.key;
    const address = location.pathname + location.search;
    if (moved && address !== currentPath && last.path === currentPath) {
      // The browser's back or forward.
      const entry = (offset: number) => active?.entries[active.index + offset];
      last.path = address;
      if (entry(-1) === address) {
        back();
      } else if (entry(1) === address) {
        forward();
      } else {
        navigate(address);
      }
      return;
    }
    const sameEntry = last.path === undefined || last.path === currentPath || moved;
    const rewritten = last.tab === activeId && last.index === active?.index;
    if (last.path !== currentPath || last.state !== state) {
      void go(currentPath, { replace: sameEntry || rewritten, state: JSON.parse(state) as AddressState });
    }
    known.current = { ...last, path: currentPath, tab: activeId, index: active?.index ?? 0, state };
  }, [location, kind, currentPath, activeId, active, state, go, navigate, back, forward]);
  return null;
}
