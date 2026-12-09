import type { RouteObject } from 'react-router';
import type { OperationExtension } from './extensions.ts';
import { ShellLayout } from '../shell/ShellLayout.tsx';
import { SignInPage } from '../auth/SignInPage.tsx';
import { ExplorerPage } from '../explorer/ExplorerPage.tsx';
import { DevicePage } from '../device/DevicePage.tsx';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';
import { Navigate } from 'react-router';

/** The route tree of the operation app; extensions add routes inside the shell (spec UIO §3). */
export function createOperationRoutes(extensions: readonly OperationExtension[] = []): RouteObject[] {
  return [
    { path: '/sign-in', element: <SignInPage /> },
    {
      path: '/',
      element: <ShellLayout />,
      children: [
        { index: true, element: <Navigate to="/explore" replace /> },
        { path: 'explore', element: <ExplorerPage /> },
        { path: 'explore/locations/:id', element: <ExplorerPage /> },
        { path: 'explore/servers/:id', element: <ExplorerPage /> },
        { path: 'devices/:id', element: <DevicePage /> },
        ...extensions.flatMap((extension) => extension.routes ?? []),
        { path: '*', element: <NotFoundPage /> },
      ],
    },
  ];
}
