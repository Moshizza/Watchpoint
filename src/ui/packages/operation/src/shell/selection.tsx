import { createContext, useContext, useMemo, useState, type ReactNode } from 'react';

interface SelectionApi {
  /** The device selected anywhere in the app (explorer row, device page); shown in the context panel. */
  deviceId: string | undefined;
  select(deviceId: string | undefined): void;
}

const SelectionContext = createContext<SelectionApi | undefined>(undefined);

export function SelectionProvider(props: { children: ReactNode }) {
  const [deviceId, select] = useState<string>();
  const api = useMemo(() => ({ deviceId, select }), [deviceId]);
  return <SelectionContext.Provider value={api}>{props.children}</SelectionContext.Provider>;
}

export function useSelection(): SelectionApi {
  const api = useContext(SelectionContext);
  if (api === undefined) {
    throw new Error('SelectionProvider is missing');
  }
  return api;
}
