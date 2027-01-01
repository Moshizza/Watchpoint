import { FileText } from 'lucide-react';
import type { OperationExtension } from '../app/extensions.ts';
import { reportPermissions } from './permissions.ts';
import { RunPage, RunsPage } from './RunPages.tsx';
import { NewSchedulePage, SchedulePage, SchedulesPage } from './SchedulePages.tsx';
import { TemplatePage, TemplatesPage } from './TemplatePages.tsx';

/** The reports of the operation UI (RPT §8.4): making them, the ones that were made, and the schedules. */
export const reportsExtension: OperationExtension = {
  id: 'reports',
  routes: [
    { path: 'reports', element: <TemplatesPage /> },
    { path: 'reports/templates/:key', element: <TemplatePage /> },
    { path: 'reports/runs', element: <RunsPage /> },
    { path: 'reports/runs/:id', element: <RunPage /> },
    { path: 'reports/schedules', element: <SchedulesPage /> },
    { path: 'reports/schedules/new/:key', element: <NewSchedulePage /> },
    { path: 'reports/schedules/:id', element: <SchedulePage /> },
  ],
  journals: [
    {
      id: 'reports',
      icon: FileText,
      labelKey: 'reportPages.title',
      path: '/reports',
      permitted: (codes) => codes.includes(reportPermissions.run),
    },
  ],
  tabTitle: (path, t) => (/^\/reports(\/|$)/.test(path) ? t('reportPages.title') : undefined),
};
