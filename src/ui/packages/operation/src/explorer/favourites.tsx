import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import { usePreferences } from '../shared/preferences.ts';

export interface Favourite {
  id: string;
  label: string;
}

interface FavouritesApi {
  items: readonly Favourite[];
  toggle(favourite: Favourite): void;
  has(id: string): boolean;
}

const FavouritesContext = createContext<FavouritesApi | undefined>(undefined);

/** Favourite devices, persisted per user (spec UIO §5.1, UIO-U-021). Shared by the navigator and the device list. */
export function FavouritesProvider(props: { children: ReactNode }) {
  const prefs = usePreferences();
  const [items, setItems] = useState<Favourite[]>(() => prefs.read<Favourite[]>('favourites', []));
  const toggle = useCallback(
    (favourite: Favourite) => {
      const next = items.some((f) => f.id === favourite.id)
        ? items.filter((f) => f.id !== favourite.id)
        : [...items, favourite];
      setItems(next);
      prefs.write('favourites', next);
    },
    [items, prefs],
  );
  const api = useMemo<FavouritesApi>(
    () => ({ items, toggle, has: (id) => items.some((f) => f.id === id) }),
    [items, toggle],
  );
  return <FavouritesContext.Provider value={api}>{props.children}</FavouritesContext.Provider>;
}

export function useFavourites(): FavouritesApi {
  const api = useContext(FavouritesContext);
  if (api === undefined) {
    throw new Error('FavouritesProvider is missing');
  }
  return api;
}
