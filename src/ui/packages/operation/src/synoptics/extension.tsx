import type { OperationExtension } from '../app/extensions.ts';
import { PlanPage } from './PlanPage.tsx';
import { PlansPage } from './PlansPage.tsx';

/** T6.02: the synoptic viewer, plugged into the shell. */
export const synopticsExtension: OperationExtension = {
  id: 'synoptics',
  routes: [
    { path: 'synoptics', element: <PlansPage /> },
    { path: 'synoptics/:id', element: <PlanPage /> },
  ],
  screens: [
    {
      id: 'synoptics',
      labelKey: 'navigator.synoptics',
      path: '/synoptics',
      permitted: (codes) => codes.includes('operate.devices.view'),
    },
  ],
  tabTitle: (path, t) => {
    if (path === '/synoptics') {
      return t('synoptics.title');
    }
    return path.startsWith('/synoptics/') ? t('synoptics.plan') : undefined;
  },
};
