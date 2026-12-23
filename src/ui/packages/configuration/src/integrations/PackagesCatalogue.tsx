import type { ColumnDef } from '@tanstack/react-table';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { DataGrid } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { InstallPackageDialog } from './InstallPackageDialog.tsx';
import type { PackageRecord } from './integrationsApi.ts';
import { compareVersions, connectionsOf, shownState } from './packageState.ts';
import { IntegrationTabs, PackageStateMark, SignatureMark } from './parts.tsx';
import { useConnections, usePackages } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** Path of a package version's page. */
export const packageRoute = (record: { id: string; version: string }) =>
  `/config/integrations/packages/${encodeURIComponent(record.id)}/${encodeURIComponent(record.version)}`;

/** `/config/integrations/packages` (UIF §7.1): one row per version of a package. */
export function PackagesCataloguePage() {
  const t = useT('app');
  const { culture } = useCulture();
  const texts = useIntegrationTexts();
  const packages = usePackages();
  const connections = useConnections().data;
  const install = usePermission('config.integrations.install');
  const [installing, setInstalling] = useState(false);
  const rows = useMemo(
    () =>
      [...(packages.data ?? [])].sort(
        (a, b) =>
          texts.packageName(a.id).localeCompare(texts.packageName(b.id), culture) ||
          compareVersions(b.version, a.version),
      ),
    [packages.data, texts, culture],
  );
  const columns = useMemo<ColumnDef<PackageRecord, unknown>[]>(
    () => [
      {
        id: 'name',
        accessorFn: (record) => texts.packageName(record.id),
        header: t('config.integrations.packages.name'),
        cell: ({ row }) => <TabLink to={packageRoute(row.original)}>{texts.packageName(row.original.id)}</TabLink>,
      },
      {
        id: 'version',
        accessorFn: (record) => record.version,
        header: t('config.integrations.packages.version'),
        size: 100,
      },
      { id: 'vendor', accessorFn: (record) => record.vendor, header: t('config.integrations.packages.vendor') },
      {
        id: 'state',
        accessorFn: (record) => record.state,
        header: t('config.integrations.packages.state'),
        cell: ({ row }) => <PackageStateMark state={shownState(row.original, rows)} />,
      },
      {
        id: 'signature',
        enableSorting: false,
        header: t('config.integrations.packages.signature'),
        cell: ({ row }) => <SignatureMark record={row.original} />,
      },
      {
        id: 'connectors',
        enableSorting: false,
        header: t('config.integrations.packages.connectors'),
        cell: ({ row }) => row.original.connectors.map((connector) => texts.typeName(connector.serverType)).join(', '),
      },
      {
        id: 'connections',
        accessorFn: (record) => connectionsOf(record, connections ?? []).length,
        header: t('config.integrations.packages.usedBy'),
        cell: ({ row }) =>
          t('config.integrations.packages.usedByCount', {
            count: connectionsOf(row.original, connections ?? []).length,
          }),
      },
    ],
    [t, texts, rows, connections],
  );
  return (
    <ConfigPage
      path="/config/integrations"
      title={t('config.integrations.packages.title')}
      error={packages.error}
      toolbar={
        install.allowed ? (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setInstalling(true);
            }}
          >
            {t('config.integrations.install.open')}
          </button>
        ) : null
      }
    >
      <IntegrationTabs current="packages" />
      <DataGrid
        data={rows}
        columns={columns}
        isLoading={packages.isLoading}
        getRowId={(record) => `${record.id}@${record.version}`}
      />
      {installing ? (
        <InstallPackageDialog
          onClose={() => {
            setInstalling(false);
          }}
        />
      ) : null}
    </ConfigPage>
  );
}
