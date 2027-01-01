import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ApiClientProvider } from '@watchpoint/api-client/react';
import { DeviceStateProvider, LiveClientProvider, createDeviceStateManager } from '@watchpoint/live';
import { useMemo, useSyncExternalStore } from 'react';
import { RouterProvider, createBrowserRouter, createMemoryRouter } from 'react-router';
import { OperationContext, type OperationServices } from './context.tsx';
import { createLiveStatusFeed } from '../shared/liveStatus.ts';
import { RefetchOnReconnect, RefetchOnRightsChange } from './RefetchOnReconnect.tsx';
import { createOperationRoutes } from './routes.tsx';
import { HeldEnter } from './HeldEnter.tsx';
import { SiteLook } from './SiteLook.tsx';

export interface OperationAppProps extends Omit<OperationServices, 'extensions' | 'liveStatus'> {
  liveStatus?: OperationServices['liveStatus'];
  extensions?: OperationServices['extensions'];
  /** Memory history for tests and the desktop shell; the browser history otherwise. */
  initialEntries?: (string | { pathname: string; state?: unknown })[];
  /** The path the app is served at, for the browser history (`/app/web`). */
  basename?: string;
}

/**
 * What was read for one person: the answers of the node and the device states. The next person, and the sign-in page, begin
 * with nothing (UIO §4.2); an answer that is still on its way ends in what nobody looks at any more.
 */
function whatIsKnown(live: OperationServices['live'], person: string | undefined) {
  return {
    person,
    client: new QueryClient({ defaultOptions: { queries: { retry: false } } }),
    manager: createDeviceStateManager({ client: live }),
  };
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
    layout,
    navigation,
    initialEntries,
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
      ...(layout === undefined ? {} : { layout }),
      ...(navigation === undefined ? {} : { navigation }),
    }),
    [platform, api, auth, live, extensions, liveStatus, sessionEvents, layout, navigation],
  );
  const person = useSyncExternalStore(
    (listener) => auth.subscribe(listener),
    () => auth.session?.user?.id,
  );
  const { client, manager } = useMemo(() => whatIsKnown(live, person), [live, person]);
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
              {/* A query stays with the client it began with: for another person it begins again. */}
              <SiteLook key={person ?? ''} />
              <HeldEnter />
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
