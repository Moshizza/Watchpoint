import type { RouteObject } from 'react-router';
import { BatchPage, UpgradesPage } from './UpgradePages.tsx';
import { ConnectionDetailsPage } from './ConnectionDetails.tsx';
import { ConnectionsPage } from './ConnectionsList.tsx';
import { ConnectionWizardPage } from './ConnectionWizard.tsx';
import { PackageDetailsPage } from './PackageDetails.tsx';
import { PackagesCataloguePage } from './PackagesCatalogue.tsx';

/** Pages of the integrations section (UIF §7, T3.11). */
export const integrationRoutes: RouteObject[] = [
  { path: 'config/integrations', element: <ConnectionsPage /> },
  { path: 'config/integrations/new', element: <ConnectionWizardPage /> },
  { path: 'config/integrations/connections/:id', element: <ConnectionDetailsPage /> },
  { path: 'config/integrations/upgrades', element: <UpgradesPage /> },
  { path: 'config/integrations/upgrades/:id', element: <BatchPage /> },
  { path: 'config/integrations/packages', element: <PackagesCataloguePage /> },
  { path: 'config/integrations/packages/:id/:version', element: <PackageDetailsPage /> },
];
