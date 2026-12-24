import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { DataGrid, type DataGridColumn } from '@watchpoint/ui';
import { useMemo } from 'react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useLocationPaths, useNameText } from '../registry/queries.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { connectionType } from './connectionType.ts';
import type { ConnectionRecord } from './integrationsApi.ts';
import { statusOf, useLiveConnections } from './live.ts';
import { ConnectionStateMark, IntegrationTabs } from './parts.tsx';
import { useConnections } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** `/config/integrations`: every connection with its live state. */
export function ConnectionsPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const paths = useLocationPaths();
  const connections = useConnections();
  const { statuses: live, accessEnded } = useLiveConnections();
  const edit = usePermission('config.integrations.edit');
  const rows = useMemo(
    () => [...(connections.data ?? [])].sort((a, b) => nameText(a.name).localeCompare(nameText(b.name), culture)),
    // New rows when a column's value can change, so that a sorted grid orders them again.
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture
    [connections.data, culture, live, paths, texts],
  );
  const columns = useMemo<DataGridColumn<ConnectionRecord>[]>(
    () => [
      {
        id: 'name',
        accessorFn: (connection) => nameText(connection.name),
        header: t('config.integrations.connections.name'),
        cell: ({ row }) => (
          <TabLink to={`/config/integrations/connections/${row.original.id}`}>
            <DraftLabel objectRef={{ type: connectionType, id: row.original.id }}>
              {nameText(row.original.name)}
            </DraftLabel>
          </TabLink>
        ),
      },
      {
        id: 'type',
        accessorFn: (connection) => texts.typeName(connection.serverType),
        header: t('config.integrations.connections.type'),
      },
      {
        id: 'state',
        accessorFn: (connection) =>
          t(`config.integrations.states.${statusOf(connection, live.get(connection.id)).state}`),
        header: t('config.integrations.status.state'),
        cell: ({ row }) => (
          <ConnectionStateMark
            state={statusOf(row.original, live.get(row.original.id)).state}
            testId={`state-${row.original.id}`}
          />
        ),
      },
      {
        id: 'reason',
        enableSorting: false,
        header: t('config.integrations.status.reason'),
        cell: ({ row }) =>
          texts.message(statusOf(row.original, live.get(row.original.id)).reason, row.original.packageId),
      },
      {
        id: 'location',
        accessorFn: (connection) => paths.get(connection.locationId) ?? connection.locationId,
        header: t('config.integrations.connections.location'),
      },
      {
        id: 'package',
        accessorFn: (connection) => `${texts.packageName(connection.packageId)} ${connection.packageVersion}`,
        header: t('config.integrations.connections.package'),
        cell: ({ row }) =>
          t('config.integrations.packages.nameAndVersion', {
            name: texts.packageName(row.original.packageId),
            version: row.original.packageVersion,
          }),
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture, as `t` does
    [t, texts, live, paths],
  );
  return (
    <ConfigPage
      path="/config/integrations"
      title={t('config.integrations.connections.title')}
      error={connections.error}
      accessEnded={accessEnded}
      toolbar={
        edit.allowed ? (
          <TabLink to="/config/integrations/new" className={primaryButtonClass}>
            {t('config.integrations.connections.add')}
          </TabLink>
        ) : null
      }
    >
      <IntegrationTabs current="connections" />
      <DataGrid
        data={rows}
        columns={columns}
        sortRows
        isLoading={connections.isLoading}
        getRowId={(connection) => connection.id}
      />
    </ConfigPage>
  );
}
