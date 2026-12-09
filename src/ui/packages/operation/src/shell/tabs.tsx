import { createContext, useContext, useEffect, useMemo, useReducer, type ReactNode } from 'react';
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
  /** Opens `path` in the active tab; `replace` rewrites the current history entry. */
  navigate(path: string, options?: { replace?: boolean }): void;
  openInNewTab(path: string): void;
  activate(id: string): void;
  close(id: string): void;
  back(): void;
  forward(): void;
}

interface State {
  tabs: TabState[];
  activeId: string;
  counter: number;
}

type Action =
  | { type: 'navigate'; path: string; replace: boolean }
  | { type: 'open'; path: string }
  | { type: 'activate'; id: string }
  | { type: 'close'; id: string }
  | { type: 'move'; delta: number };

const makeTab = (counter: number, path: string): TabState => ({ id: `tab-${counter}`, entries: [path], index: 0 });

function update(state: State, id: string, change: (tab: TabState) => TabState): State {
  return { ...state, tabs: state.tabs.map((tab) => (tab.id === id ? change(tab) : tab)) };
}

function reduce(state: State, action: Action): State {
  switch (action.type) {
    case 'navigate':
      return update(state, state.activeId, (tab) => {
        if (tab.entries[tab.index] === action.path) {
          return tab;
        }
        const kept = tab.entries.slice(0, action.replace ? tab.index : tab.index + 1);
        const entries = [...kept, action.path].slice(-maxTabHistory);
        return { ...tab, entries, index: entries.length - 1 };
      });
    case 'open': {
      const counter = state.counter + 1;
      const tab = makeTab(counter, action.path);
      return { tabs: [...state.tabs, tab], activeId: tab.id, counter };
    }
    case 'activate':
      return state.tabs.some((tab) => tab.id === action.id) ? { ...state, activeId: action.id } : state;
    case 'close': {
      if (state.tabs.length === 1) {
        return state;
      }
      const at = state.tabs.findIndex((tab) => tab.id === action.id);
      const tabs = state.tabs.filter((tab) => tab.id !== action.id);
      const activeId =
        action.id === state.activeId ? (tabs[Math.min(at, tabs.length - 1)]?.id ?? state.activeId) : state.activeId;
      return { ...state, tabs, activeId };
    }
    case 'move':
      return update(state, state.activeId, (tab) => {
        const index = tab.index + action.delta;
        return index < 0 || index >= tab.entries.length ? tab : { ...tab, index };
      });
  }
}

const TabsContext = createContext<TabsApi | undefined>(undefined);

export function useTabs(): TabsApi {
  const api = useContext(TabsContext);
  if (api === undefined) {
    throw new Error('TabsProvider is missing');
  }
  return api;
}

/** Tab state of the shell: each tab has its own history; the active tab's route renders in the main area. */
export function TabsProvider(props: { initialPath: string; onPath?: (path: string) => void; children: ReactNode }) {
  const [state, dispatch] = useReducer(reduce, undefined, (): State => {
    const tab = makeTab(1, props.initialPath);
    return { tabs: [tab], activeId: tab.id, counter: 1 };
  });
  const active = state.tabs.find((tab) => tab.id === state.activeId) ?? state.tabs[0];
  const currentPath = active?.entries[active.index] ?? props.initialPath;
  const { onPath } = props;
  useEffect(() => {
    onPath?.(currentPath);
  }, [currentPath, onPath]);

  const api = useMemo<TabsApi>(
    () => ({
      tabs: state.tabs,
      activeId: state.activeId,
      currentPath,
      canGoBack: (active?.index ?? 0) > 0,
      canGoForward: active !== undefined && active.index < active.entries.length - 1,
      navigate: (path, options) => {
        dispatch({ type: 'navigate', path, replace: options?.replace ?? false });
      },
      openInNewTab: (path) => {
        dispatch({ type: 'open', path });
      },
      activate: (id) => {
        dispatch({ type: 'activate', id });
      },
      close: (id) => {
        dispatch({ type: 'close', id });
      },
      back: () => {
        dispatch({ type: 'move', delta: -1 });
      },
      forward: () => {
        dispatch({ type: 'move', delta: 1 });
      },
    }),
    [state, active, currentPath],
  );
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
