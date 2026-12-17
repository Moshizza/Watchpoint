import { createContext, useContext, useEffect, useMemo, useReducer, useRef, type ReactNode } from 'react';
import { useRoutes } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { createTabRoutes } from '../app/routes.tsx';

/** History kept per tab (spec UIO §4.2). */
export const maxTabHistory = 50;

export interface TabState {
  id: string;
  entries: string[];
  index: number;
}

export interface TabsApi {
  tabs: readonly TabState[];
  activeId: string;
  /** Path (with query) shown in the active tab. */
  currentPath: string;
  canGoBack: boolean;
  canGoForward: boolean;
  /** The side shown: `operation`, or an extension's side (UIF §4). */
  side: string;
  /** Shows a side with the tabs it had (its home path the first time). */
  switchSide(id: string): void;
  /** Opens `path` in the active tab (of the side the path belongs to); `replace` rewrites the current history entry. */
  navigate(path: string, options?: { replace?: boolean }): void;
  openInNewTab(path: string): void;
  activate(id: string): void;
  close(id: string): void;
  back(): void;
  forward(): void;
  /**
   * Installs the guard asked before the shown route changes (navigate, back/forward, another tab or side, closing the
   * active tab), e.g. an editor with unsaved changes (UIF §6); returns the function that removes it.
   */
  setLeaveGuard(guard: LeaveGuard): () => void;
}

/**
 * Asked before the shown route changes: true lets it happen now; false holds it, and the guard calls `proceed` later
 * to let it happen after all (e.g. once the user confirmed leaving).
 */
export type LeaveGuard = (proceed: () => void) => boolean;

/** A side of the shell as the tabs see it: the paths under `root` belong to it. */
export interface TabSide {
  id: string;
  root: string;
  home: string;
}

/** The operation side: every path that belongs to no other side. */
export const operationSide = 'operation';

interface SideTabs {
  tabs: TabState[];
  activeId: string;
}

interface State {
  sides: Record<string, SideTabs>;
  side: string;
  counter: number;
}

type Action =
  | { type: 'navigate'; path: string; replace: boolean }
  | { type: 'open'; path: string }
  | { type: 'activate'; id: string }
  | { type: 'close'; id: string }
  | { type: 'move'; delta: number }
  | { type: 'side'; id: string; home: string };

const makeTab = (counter: number, path: string): TabState => ({ id: `tab-${counter}`, entries: [path], index: 0 });

/** The side `path` belongs to. */
export function sideOf(path: string, sides: readonly TabSide[]): string {
  const found = sides.find(
    (side) => path === side.root || path.startsWith(`${side.root}/`) || path.startsWith(`${side.root}?`),
  );
  return found?.id ?? operationSide;
}

function current(state: State): SideTabs {
  const side = state.sides[state.side];
  if (side === undefined) {
    throw new Error(`Unknown side ${state.side}`);
  }
  return side;
}

function withSide(state: State, change: (side: SideTabs) => SideTabs): State {
  return { ...state, sides: { ...state.sides, [state.side]: change(current(state)) } };
}

function update(state: State, id: string, change: (tab: TabState) => TabState): State {
  return withSide(state, (side) => ({ ...side, tabs: side.tabs.map((tab) => (tab.id === id ? change(tab) : tab)) }));
}

/** Shows side `id`, opening its first tab on `home` when it has none. */
function show(state: State, id: string, home: string): State {
  if (state.sides[id] !== undefined) {
    return state.side === id ? state : { ...state, side: id };
  }
  const counter = state.counter + 1;
  const tab = makeTab(counter, home);
  return { sides: { ...state.sides, [id]: { tabs: [tab], activeId: tab.id } }, side: id, counter };
}

function createReducer(sides: readonly TabSide[]) {
  return function reduce(state: State, action: Action): State {
    switch (action.type) {
      case 'side':
        return show(state, action.id, action.home);
      case 'navigate': {
        const target = sideOf(action.path, sides);
        if (target !== state.side) {
          // A path of another side opens there, in its active tab (or as its first tab).
          const shown = show(state, target, action.path);
          return shown.sides[target] === state.sides[target] ? reduce(shown, action) : shown;
        }
        const side = current(state);
        return update(state, side.activeId, (tab) => {
          if (tab.entries[tab.index] === action.path) {
            return tab;
          }
          const kept = tab.entries.slice(0, action.replace ? tab.index : tab.index + 1);
          const entries = [...kept, action.path].slice(-maxTabHistory);
          return { ...tab, entries, index: entries.length - 1 };
        });
      }
      case 'open': {
        const target = sideOf(action.path, sides);
        const counter = state.counter + 1;
        const tab = makeTab(counter, action.path);
        const existing = state.sides[target];
        const next: SideTabs =
          existing === undefined
            ? { tabs: [tab], activeId: tab.id }
            : { tabs: [...existing.tabs, tab], activeId: tab.id };
        return { sides: { ...state.sides, [target]: next }, side: target, counter };
      }
      case 'activate':
        return withSide(state, (side) =>
          side.tabs.some((tab) => tab.id === action.id) ? { ...side, activeId: action.id } : side,
        );
      case 'close':
        return withSide(state, (side) => {
          if (side.tabs.length === 1) {
            return side;
          }
          const at = side.tabs.findIndex((tab) => tab.id === action.id);
          const tabs = side.tabs.filter((tab) => tab.id !== action.id);
          const activeId =
            action.id === side.activeId ? (tabs[Math.min(at, tabs.length - 1)]?.id ?? side.activeId) : side.activeId;
          return { tabs, activeId };
        });
      case 'move': {
        const side = current(state);
        return update(state, side.activeId, (tab) => {
          const index = tab.index + action.delta;
          return index < 0 || index >= tab.entries.length ? tab : { ...tab, index };
        });
      }
    }
  };
}

const TabsContext = createContext<TabsApi | undefined>(undefined);

export function useTabs(): TabsApi {
  const api = useContext(TabsContext);
  if (api === undefined) {
    throw new Error('TabsProvider is missing');
  }
  return api;
}

const noSides: readonly TabSide[] = [];
const noTabs: SideTabs = { tabs: [], activeId: '' };

/**
 * Tab state of the shell: each tab has its own history; the active tab's route renders in the main area. Each side
 * (operation, configuration) has its own tabs, kept while the other side is shown.
 */
export function TabsProvider(props: {
  initialPath: string;
  onPath?: (path: string) => void;
  sides?: readonly TabSide[];
  children: ReactNode;
}) {
  const sides = props.sides ?? noSides;
  const reduce = useMemo(() => createReducer(sides), [sides]);
  const [state, dispatch] = useReducer(reduce, undefined, (): State => {
    const tab = makeTab(1, props.initialPath);
    const side = sideOf(props.initialPath, sides);
    return { sides: { [side]: { tabs: [tab], activeId: tab.id } }, side, counter: 1 };
  });
  const tabsOfSide = state.sides[state.side] ?? noTabs;
  const active = tabsOfSide.tabs.find((tab) => tab.id === tabsOfSide.activeId) ?? tabsOfSide.tabs[0];
  const currentPath = active?.entries[active.index] ?? props.initialPath;
  const { onPath } = props;
  const guard = useRef<LeaveGuard | undefined>(undefined);
  useEffect(() => {
    onPath?.(currentPath);
  }, [currentPath, onPath]);

  const api = useMemo<TabsApi>(() => {
    // Runs `action` unless the guard holds it; a held action runs when the guard calls `proceed`.
    const leave = (action: () => void) => {
      const current = guard.current;
      if (current === undefined || current(action)) {
        action();
      }
    };
    return {
      tabs: tabsOfSide.tabs,
      activeId: tabsOfSide.activeId,
      currentPath,
      canGoBack: (active?.index ?? 0) > 0,
      canGoForward: active !== undefined && active.index < active.entries.length - 1,
      side: state.side,
      switchSide: (id) => {
        const side = sides.find((s) => s.id === id);
        leave(() => {
          dispatch({ type: 'side', id, home: side?.home ?? '/explore' });
        });
      },
      navigate: (path, options) => {
        leave(() => {
          dispatch({ type: 'navigate', path, replace: options?.replace ?? false });
        });
      },
      openInNewTab: (path) => {
        leave(() => {
          dispatch({ type: 'open', path });
        });
      },
      activate: (id) => {
        const run = () => {
          dispatch({ type: 'activate', id });
        };
        if (id === tabsOfSide.activeId) {
          run();
        } else {
          leave(run);
        }
      },
      close: (id) => {
        const run = () => {
          dispatch({ type: 'close', id });
        };
        if (id === tabsOfSide.activeId) {
          leave(run);
        } else {
          run();
        }
      },
      back: () => {
        leave(() => {
          dispatch({ type: 'move', delta: -1 });
        });
      },
      forward: () => {
        leave(() => {
          dispatch({ type: 'move', delta: 1 });
        });
      },
      setLeaveGuard: (next) => {
        guard.current = next;
        return () => {
          if (guard.current === next) {
            guard.current = undefined;
          }
        };
      },
    };
  }, [tabsOfSide, state.side, active, currentPath, sides]);
  return <TabsContext.Provider value={api}>{props.children}</TabsContext.Provider>;
}

/** The route of the active tab, rendered against the tab's own history entry (not the browser location). */
export function TabView() {
  const { extensions } = useOperation();
  const { currentPath } = useTabs();
  const routes = useMemo(() => createTabRoutes(extensions), [extensions]);
  const url = new URL(currentPath, 'http://tab.invalid');
  return useRoutes(routes, { pathname: url.pathname, search: url.search });
}
