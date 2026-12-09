import { createContext, useContext, type ReactNode } from 'react';
import { useLiveCommands } from './hooks.ts';
import type { CommandItem } from './model.ts';

interface MyCommands {
  items: CommandItem[];
  byId: ReadonlyMap<string, CommandItem>;
  ready: boolean;
}

const MyCommandsContext = createContext<MyCommands | undefined>(undefined);

/**
 * One `commands` subscription (`{ mine: true }`) shared by every command button's inline status and the command
 * journal's "my commands" view (UIO §10). Mounted once by the operation shell.
 */
export function MyCommandsProvider(props: { children: ReactNode }) {
  const live = useLiveCommands({ mine: true });
  return <MyCommandsContext.Provider value={live}>{props.children}</MyCommandsContext.Provider>;
}

export function useMyCommands(): MyCommands {
  const value = useContext(MyCommandsContext);
  if (value === undefined) {
    throw new Error('MyCommandsProvider is missing');
  }
  return value;
}
