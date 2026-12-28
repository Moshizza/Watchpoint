import type { RouteObject } from 'react-router';
import type { OperationExtension } from './extensions.ts';
import { ShellLayout } from '../shell/ShellLayout.tsx';
import { SignInPage } from '../auth/SignInPage.tsx';
import { ExplorerPage } from '../explorer/ExplorerPage.tsx';
import { DevicePage } from '../device/DevicePage.tsx';
import { TabRedirect } from '../shell/TabRedirect.tsx';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';

/** Routes shown inside a tab; extensions add theirs here (spec UIO §3). */
export function createTabRoutes(extensions: readonly OperationExtension[] = []): RouteObject[] {
  return [
    { index: true, element: <TabRedirect to="/explore" /> },
    { path: 'explore', element: <ExplorerPage /> },
    { path: 'explore/locations/:id', element: <ExplorerPage scope="location" /> },
    { path: 'explore/servers/:id', element: <ExplorerPage scope="server" /> },
    { path: 'devices/:id', element: <DevicePage /> },
    ...extensions.flatMap((extension) => extension.routes ?? []),
    { path: '*', element: <NotFoundPage /> },
  ];
}

/** The outer route tree: sign-in, and the shell that hosts the tabs. */
export function createOperationRoutes(): RouteObject[] {
  return [
    { path: '/sign-in', element: <SignInPage /> },
    { path: '/auth/callback', element: <SignInPage returned /> },
    { path: '/*', element: <ShellLayout /> },
  ];
}
