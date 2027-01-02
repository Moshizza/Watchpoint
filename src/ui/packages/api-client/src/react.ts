import { useMutation, useQuery, type UseMutationOptions, type UseQueryOptions } from '@tanstack/react-query';
import { createContext, createElement, useContext, type ReactNode } from 'react';
import type { ApiClient } from './client.ts';
import type { ApiError } from './errors.ts';

const ApiContext = createContext<ApiClient | undefined>(undefined);

/** Makes the API client available to the query hooks. */
export function ApiClientProvider(props: { client: ApiClient; children: ReactNode }) {
  return createElement(ApiContext.Provider, { value: props.client }, props.children);
}

export function useApiClient(): ApiClient {
  const client = useContext(ApiContext);
  if (client === undefined) {
    throw new Error('ApiClientProvider is missing');
  }
  return client;
}

export interface QueryParams {
  params?: { path?: Record<string, unknown>; query?: Record<string, unknown> };
}

/** GET with TanStack Query; the query key is `[path, params]` (spec UIC §4). */
export function useApiQuery<TData = unknown>(
  path: string,
  params?: QueryParams['params'],
  options?: Omit<UseQueryOptions<TData, ApiError>, 'queryKey' | 'queryFn'>,
) {
  const api = useApiClient();
  return useQuery<TData, ApiError>({
    ...options,
    queryKey: [path, params],
    queryFn: async () => {
      const get = api.GET as unknown as (p: string, init?: unknown) => Promise<{ data: unknown }>;
      return (await get(path, params === undefined ? undefined : { params })).data as TData;
    },
  });
}

export interface MutationVariables {
  params?: QueryParams['params'];
  body?: unknown;
  /** Extra request headers, e.g. an `Idempotency-Key` of the caller. */
  headers?: Record<string, string>;
}

/** POST/PATCH/DELETE with TanStack Query. */
export function useApiMutation<TData = unknown>(
  method: 'POST' | 'PATCH' | 'DELETE',
  path: string,
  options?: Omit<UseMutationOptions<TData, ApiError, MutationVariables>, 'mutationFn'>,
) {
  const api = useApiClient();
  return useMutation<TData, ApiError, MutationVariables>({
    ...options,
    mutationFn: async (variables) => {
      const call = api[method] as unknown as (p: string, init?: unknown) => Promise<{ data: unknown }>;
      return (await call(path, variables)).data as TData;
    },
  });
}
