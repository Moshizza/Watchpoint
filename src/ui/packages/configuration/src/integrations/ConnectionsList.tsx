import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { DataGrid, type DataGridColumn } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useLocationPaths, useNameText } from '../registry/queries.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { connectionType } from './connectionType.ts';
import type { ConnectionRecord } from './integrationsApi.ts';
import { statusOf, useLiveConnections } from './live.ts';
import { ConnectionStateMark, IntegrationTabs, Mark } from './parts.tsx';
import { useConnections } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';
import { UpgradeDialog } from './UpgradeDialog.tsx';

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
  const publish = usePermission('config.publish');
  const upgrades = edit.allowed && publish.allowed;
  const [chosen, setChosen] = useState<ReadonlySet<string>>(new Set());
  const [upgrading, setUpgrading] = useState(false);
  // Only what still can be upgraded stays chosen; one package at a time.
  const selected = (connections.data ?? []).filter((c) => chosen.has(c.id) && c.updateAvailable != null);
  const chosenPackage = selected[0]?.packageId;
  const rows = useMemo(
    () => [...(connections.data ?? [])].sort((a, b) => nameText(a.name).localeCompare(nameText(b.name), culture)),
    // New rows when a column's value can change, so that a sorted grid orders them again.
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture
    [connections.data, culture, live, paths, texts],
  );
  const columns = useMemo<DataGridColumn<ConnectionRecord>[]>(
    () => [
      ...(upgrades
        ? [
            {
              id: 'choose',
              enableSorting: false,
              header: t('config.integrations.upgrades.choose'),
              cell: ({ row }: { row: { original: ConnectionRecord } }) =>
                row.original.updateAvailable == null ||
                row.original.upgrading === true ||
                row.original.deleting === true ? null : (
                  <input
                    type="checkbox"
                    aria-label={t('config.integrations.upgrades.chooseOne', { name: nameText(row.original.name) })}
                    checked={chosen.has(row.original.id)}
                    disabled={chosenPackage !== undefined && chosenPackage !== row.original.packageId}
                    // The grid takes Space and the arrows for its rows: the box keeps its own keys.
                    onKeyDown={(event) => {
                      event.stopPropagation();
                    }}
                    onChange={(event) => {
                      const next = new Set(chosen);
                      if (event.target.checked) {
                        next.add(row.original.id);
                      } else {
                        next.delete(row.original.id);
                      }
                      setChosen(next);
                    }}
                  />
                ),
            },
          ]
        : []),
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
        cell: ({ row }) =>
          row.original.deleting === true ? (
            <Mark tone="info" testId={`deleting-${row.original.id}`}>
              {t('config.integrations.delete.mark')}
            </Mark>
          ) : (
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
          row.original.deleting === true
            ? ''
            : texts.message(statusOf(row.original, live.get(row.original.id)).reason, row.original.packageId),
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
        cell: ({ row }) => (
          <span className="flex flex-wrap items-center gap-2">
            {t('config.integrations.packages.nameAndVersion', {
              name: texts.packageName(row.original.packageId),
              version: row.original.packageVersion,
            })}
            {row.original.upgrading === true ? (
              <Mark tone="info" testId={`upgrading-${row.original.id}`}>
                {t('config.integrations.upgrades.upgrading')}
              </Mark>
            ) : row.original.updateAvailable == null ? null : (
              <Mark tone="warning" testId={`update-${row.original.id}`}>
                {t('config.integrations.upgrades.available', { version: row.original.updateAvailable })}
              </Mark>
            )}
          </span>
        ),
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture, as `t` does
    [t, texts, live, paths, upgrades, chosen, chosenPackage],
  );
  return (
    <ConfigPage
      path="/config/integrations"
      title={t('config.integrations.connections.title')}
      error={connections.error}
      accessEnded={accessEnded}
      toolbar={
        edit.allowed ? (
          <>
            {upgrades ? (
              <button
                type="button"
                className={buttonClass}
                disabled={selected.length === 0}
                onClick={() => {
                  setUpgrading(true);
                }}
              >
                {t('config.integrations.upgrades.upgradeChosen', { count: selected.length })}
              </button>
            ) : null}
            <TabLink to="/config/integrations/new" className={primaryButtonClass}>
              {t('config.integrations.connections.add')}
            </TabLink>
          </>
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
      {upgrading ? (
        <UpgradeDialog
          connections={selected}
          all={connections.data ?? []}
          // The ticks stay after giving up, so that the button can take the keyboard back.
          onClose={() => {
            setUpgrading(false);
          }}
          onStarted={() => {
            setChosen(new Set());
          }}
        />
      ) : null}
    </ConfigPage>
  );
}
