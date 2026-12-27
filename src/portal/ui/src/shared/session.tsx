import { useQuery, useQueryClient } from '@tanstack/react-query';
import { createContext, use, useCallback } from 'react';
import type { Api, Me, Permission, Session } from '../api.ts';

export const ApiContext = createContext<Api | undefined>(undefined);
export const MeContext = createContext<Me | undefined>(undefined);

export function useApi(): Api {
  const api = use(ApiContext);
  if (api === undefined) {
    throw new Error('ApiContext is missing.');
  }
  return api;
}

/** The person who is signed in; only below the frame that asks for a sign-in. */
export function useMe(): Me {
  const me = use(MeContext);
  if (me === undefined) {
    throw new Error('MeContext is missing.');
  }
  return me;
}

export const may = (me: Me, permission: Permission): boolean => me.permissions.includes(permission);

/** Whether a list needs the name of the customer: a customer sees only its own. */
export const manyCustomers = (me: Me) => !me.roles.some((role) => role.startsWith('customer.'));

const key = ['session'];

export function useSession() {
  const api = useApi();
  return useQuery<Session>({ queryKey: key, queryFn: () => api.session(), staleTime: Infinity });
}

/** Asks again who is signed in; needed after every step of the sign-in, because a new session has a new token. */
export function useSessionChanged(): () => Promise<void> {
  const queries = useQueryClient();
  return useCallback(async () => {
    // What the person before saw is not for the next one, so it goes before the next one is known.
    queries.removeQueries({ type: 'inactive', predicate: (query) => query.queryKey[0] !== key[0] });
    await queries.refetchQueries({ queryKey: key });
  }, [queries]);
}
