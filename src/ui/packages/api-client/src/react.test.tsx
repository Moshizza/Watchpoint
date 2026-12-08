// @vitest-environment happy-dom
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it } from 'vitest';
import { createApiClient } from './client.ts';
import { ApiClientProvider, useApiQuery } from './react.ts';
import { fakeAuth, json, scriptedTransport } from './testing.ts';

describe('query hooks', () => {
  it('UIC-U-005 useApiQuery reads through the API client with the query key [path, params]', async () => {
    const transport = scriptedTransport(json({ items: [1, 2] }));
    const api = createApiClient({
      baseUrl: 'https://wp.test',
      auth: fakeAuth(),
      language: () => 'en',
      fetch: transport.fetch,
    });
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>
        <ApiClientProvider client={api}>{children}</ApiClientProvider>
      </QueryClientProvider>
    );

    const { result } = renderHook(() => useApiQuery('/api/v1/locations', { query: { limit: 2 } }), { wrapper });

    await waitFor(() => {
      expect(result.current.data).toEqual({ items: [1, 2] });
    });
    expect(transport.requests[0]?.url).toBe('https://wp.test/api/v1/locations?limit=2');
    expect(queryClient.getQueryCache().getAll()[0]?.queryKey).toEqual(['/api/v1/locations', { query: { limit: 2 } }]);
  });
});
