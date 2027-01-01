import { Workflow } from 'lucide-react';
import type { OperationExtension } from '../app/extensions.ts';
import { operationPermissions } from '../permissions/permissions.ts';
import { AutomationsPage } from './AutomationsPage.tsx';
import { RunPage } from './RunPage.tsx';
import { ScreenPanels } from './ScreenPanels.tsx';
import { TasksBadge, TasksPopup, TasksProvider } from './Tasks.tsx';

/** T8.02: the runs of automations, their starts by hand and their questions (spec AUT §10), plugged into the shell. */
export const automationsExtension: OperationExtension = {
  id: 'automations',
  provider: (children) => <TasksProvider>{children}</TasksProvider>,
  routes: [
    { path: 'automations', element: <AutomationsPage /> },
    { path: 'automations/runs/:id', element: <RunPage /> },
  ],
  topBar: <TasksBadge />,
  popups: { question: <TasksPopup />, automation: <ScreenPanels /> },
  screens: [
    {
      id: 'automations',
      icon: Workflow,
      labelKey: 'navigator.automations',
      path: '/automations',
      permitted: (codes) =>
        codes.includes(operationPermissions.automationsView) || codes.includes(operationPermissions.automationsAnswer),
    },
  ],
  tabTitle: (path, t) =>
    /^\/automations(\?|$)/.test(path)
      ? t('navigator.automations')
      : path.startsWith('/automations/runs/')
        ? t('automations.run.title')
        : undefined,
};
