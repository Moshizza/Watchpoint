import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ApiClientProvider } from '@watchpoint/api-client/react';
import { DeviceStateProvider, LiveClientProvider, createDeviceStateManager } from '@watchpoint/live';
import { useMemo } from 'react';
import { RouterProvider, createBrowserRouter, createMemoryRouter } from 'react-router';
import { OperationContext, type OperationServices } from './context.tsx';
import { createLiveStatusFeed } from '../shared/liveStatus.ts';
import { RefetchOnReconnect, RefetchOnRightsChange } from './RefetchOnReconnect.tsx';
import { createOperationRoutes } from './routes.tsx';

export interface OperationAppProps extends Omit<OperationServices, 'extensions' | 'liveStatus'> {
  liveStatus?: OperationServices['liveStatus'];
  extensions?: OperationServices['extensions'];
  /** Memory history for tests and the desktop shell; the browser history otherwise. */
  initialEntries?: string[];
  queryClient?: QueryClient;
  /** The path the app is served at, for the browser history (`/app/web`). */
  basename?: string;
}

/** Root of the operation UI: providers and the route tree. The hosting app supplies the platform adapter. */
export function OperationApp(props: OperationAppProps) {
  const {
    platform,
    api,
    auth,
    live,
    extensions = [],
    liveStatus: suppliedStatus,
    sessionEvents,
    idleLockMs,
    layout,
    navigation,
    initialEntries,
    queryClient,
    basename,
  } = props;
  const liveStatus = useMemo(() => suppliedStatus ?? createLiveStatusFeed(), [suppliedStatus]);
  const services = useMemo<OperationServices>(
    () => ({
      platform,
      api,
      auth,
      live,
      extensions,
      liveStatus,
      ...(sessionEvents ? { sessionEvents } : {}),
      ...(idleLockMs === undefined ? {} : { idleLockMs }),
      ...(layout === undefined ? {} : { layout }),
      ...(navigation === undefined ? {} : { navigation }),
    }),
    [platform, api, auth, live, extensions, liveStatus, sessionEvents, idleLockMs, layout, navigation],
  );
  const client = useMemo(
    () => queryClient ?? new QueryClient({ defaultOptions: { queries: { retry: false } } }),
    [queryClient],
  );
  const manager = useMemo(() => createDeviceStateManager({ client: live }), [live]);
  const router = useMemo(() => {
    const routes = createOperationRoutes();
    return initialEntries === undefined
      ? createBrowserRouter(routes, basename === undefined ? {} : { basename })
      : createMemoryRouter(routes, { initialEntries });
  }, [initialEntries, basename]);

  return (
    <OperationContext.Provider value={services}>
      <QueryClientProvider client={client}>
        <ApiClientProvider client={api}>
          <LiveClientProvider client={live}>
            <DeviceStateProvider manager={manager}>
              <RefetchOnReconnect />
              <RefetchOnRightsChange />
              <RouterProvider router={router} />
            </DeviceStateProvider>
          </LiveClientProvider>
        </ApiClientProvider>
      </QueryClientProvider>
    </OperationContext.Provider>
  );
}
