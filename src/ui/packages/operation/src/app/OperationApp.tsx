import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ApiClientProvider } from '@watchpoint/api-client/react';
import { DeviceStateProvider, createDeviceStateManager } from '@watchpoint/live';
import { useMemo } from 'react';
import { RouterProvider, createBrowserRouter, createMemoryRouter } from 'react-router';
import { OperationContext, type OperationServices } from './context.tsx';
import { createOperationRoutes } from './routes.tsx';

export interface OperationAppProps extends Omit<OperationServices, 'extensions'> {
  extensions?: OperationServices['extensions'];
  /** Memory history for tests and the desktop shell; the browser history otherwise. */
  initialEntries?: string[];
  queryClient?: QueryClient;
}

/** Root of the operation UI: providers and the route tree. The hosting app supplies the platform adapter. */
export function OperationApp(props: OperationAppProps) {
  const { platform, api, auth, live, extensions = [], sessionEvents, idleLockMs, initialEntries, queryClient } = props;
  const services = useMemo<OperationServices>(
    () => ({
      platform,
      api,
      auth,
      live,
      extensions,
      ...(sessionEvents ? { sessionEvents } : {}),
      ...(idleLockMs === undefined ? {} : { idleLockMs }),
    }),
    [platform, api, auth, live, extensions, sessionEvents, idleLockMs],
  );
  const client = useMemo(
    () => queryClient ?? new QueryClient({ defaultOptions: { queries: { retry: false } } }),
    [queryClient],
  );
  const manager = useMemo(() => createDeviceStateManager({ client: live }), [live]);
  const router = useMemo(() => {
    const routes = createOperationRoutes(extensions);
    return initialEntries === undefined ? createBrowserRouter(routes) : createMemoryRouter(routes, { initialEntries });
  }, [extensions, initialEntries]);

  return (
    <OperationContext.Provider value={services}>
      <QueryClientProvider client={client}>
        <ApiClientProvider client={api}>
          <DeviceStateProvider manager={manager}>
            <RouterProvider router={router} />
          </DeviceStateProvider>
        </ApiClientProvider>
      </QueryClientProvider>
    </OperationContext.Provider>
  );
}
