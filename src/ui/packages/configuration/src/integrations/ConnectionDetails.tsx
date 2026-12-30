import { useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { useState } from 'react';
import { useParams } from 'react-router';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { registryKeys, useNameText } from '../registry/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { DeleteConnection, useConnectionDeletion } from './ConnectionDeletion.tsx';
import { ConnectionEditor } from './ConnectionEditor.tsx';
import { DiagnosticsSection } from './Diagnostics.tsx';
import { DiscoveryReview } from './DiscoveryReview.tsx';
import type { ConnectionRecord, Reconciliation } from './integrationsApi.ts';
import { InventoryStatus } from './InventoryStatus.tsx';
import { statusOf, useLiveConnections } from './live.ts';
import { packageRoute } from './PackagesCatalogue.tsx';
import { ConnectionStateMark, Fact } from './parts.tsx';
import { integrationKeys, useConnection, useIntegrationsApi } from './queries.ts';
import { StateTimeline } from './StateTimeline.tsx';
import { UpgradeSection } from './UpgradeSection.tsx';
import { useIntegrationTexts } from './texts.ts';

const counterNames = [
  'observationsAccepted',
  'observationsRejected',
  'unknownDevices',
  'commandsSucceeded',
  'commandsFailed',
  'commandLatencyP95Ms',
  'sourceTimesBack',
] as const;

/** Neither the counters nor the inventory are on the live topic: read again this often, and sooner while an inventory or its deletion runs. */
const pollMs = (connection: ConnectionRecord | undefined) =>
  (connection?.status.inventory?.run ?? null) === null && connection?.deleting !== true ? 15_000 : 2_000;

/** The servers of the connection, each with a link to its devices in the grid. */
function ConnectionDevices(props: { connection: ConnectionRecord; running: boolean; canEdit: boolean }) {
  const t = useT('app');
  const nameText = useNameText();
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const { connection } = props;
  const servers = useQuery({
    queryKey: integrationKeys.servers(connection.id),
    queryFn: () => integrations.servers(connection.id),
  });
  const discovered = useQuery({
    queryKey: integrationKeys.discovered(connection.id),
    queryFn: () => integrations.discovered(connection.id),
  });
  const [busy, setBusy] = useState(false);
  const [result, setResult] = useState<Reconciliation | undefined>(undefined);
  const [reviewing, setReviewing] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const fresh = (discovered.data ?? []).filter((record) => record.status === 'new').length;
  const rediscover = async () => {
    setBusy(true);
    setError(undefined);
    try {
      setResult(await integrations.rediscover(connection.id));
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: integrationKeys.discovered(connection.id) }),
        queryClient.invalidateQueries({ queryKey: integrationKeys.servers(connection.id) }),
        queryClient.invalidateQueries({ queryKey: registryKeys.servers }),
      ]);
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };
  return (
    <section aria-label={t('config.integrations.details.devices')} className="flex flex-col gap-2 text-sm">
      <h2 className="text-base font-medium">{t('config.integrations.details.devices')}</h2>
      {servers.error === null ? null : <PageError error={servers.error} />}
      {servers.data?.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.integrations.details.noServers')}</p>
      ) : (
        <ul>
          {(servers.data ?? []).map((server) => (
            <li key={server.id}>
              <TabLink to={`/config/devices?server=${encodeURIComponent(server.id)}`} className="underline">
                {t('config.integrations.details.devicesOf', {
                  server: nameText(server.displayName) || server.vendorName,
                })}
              </TabLink>
            </li>
          ))}
        </ul>
      )}
      <div className="flex flex-wrap items-center gap-2">
        {props.canEdit ? (
          <button
            type="button"
            className={buttonClass}
            disabled={busy || !props.running}
            onClick={() => void rediscover()}
          >
            {t('config.integrations.details.rediscover')}
          </button>
        ) : null}
        {fresh === 0 && result === undefined ? null : (
          <button
            type="button"
            className={buttonClass}
            aria-expanded={reviewing}
            onClick={() => {
              setReviewing(!reviewing);
            }}
          >
            {t('config.integrations.details.review', { count: fresh })}
          </button>
        )}
      </div>
      {result === undefined ? null : (
        <p role="status" data-testid="rediscover-result">
          {t('config.integrations.details.rediscovered', {
            found: result.newDiscovered,
            updated: result.updated,
            orphaned: result.orphaned,
            imported: result.imported,
          })}
        </p>
      )}
      {error === undefined ? null : <PageError error={error} />}
      {reviewing ? (
        <DiscoveryReview
          connectionId={connection.id}
          defaultLocation={connection.locationId}
          {...(result === undefined ? {} : { reconciliation: result })}
        />
      ) : null}
    </section>
  );
}

/** `/config/integrations/connections/:id` (UIF §7.3). */
export function ConnectionDetailsPage() {
  const params = useParams();
  const id = params['id'] ?? '';
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const query = useConnection(id, { pollMs });
  const { statuses: live, accessEnded } = useLiveConnections();
  const operate = usePermission('config.integrations.operate');
  const edit = usePermission('config.integrations.edit');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const connection = query.data;
  const deletion = useConnectionDeletion(connection, query.error);
  if (connection === undefined) {
    return (
      <ConfigPage path="/config/integrations" title={t('config.integrations.connection')} error={query.error}>
        <p className="text-sm text-wp-text-muted">{t('config.integrations.loading')}</p>
      </ConfigPage>
    );
  }
  if (deletion.running) {
    return (
      <ConfigPage accessEnded={accessEnded} path="/config/integrations" title={nameText(connection.name)}>
        <div role="status" className="flex flex-col gap-1 text-sm" data-testid="connection-deleting">
          <p className="font-medium">{t(`config.integrations.delete.${deletion.gone ? 'done' : 'running'}`)}</p>
          {deletion.gone ? null : <p className="text-wp-text-muted">{t('config.integrations.delete.goesOn')}</p>}
        </div>
      </ConfigPage>
    );
  }
  const status = statusOf(connection, live.get(connection.id));
  const running = status.state === 'connected' || status.state === 'degraded';
  const stopped = status.state === 'disabled' || status.state === 'configured';
  const time = (at: string | null) =>
    at === null || at === ''
      ? t('config.integrations.status.never')
      : formatDateTime(at, { culture, timeZone, style: 'medium' });
  const refresh = () =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: integrationKeys.connections }),
      // Starting and stopping change the connection's version: the editor below must know it.
      queryClient.invalidateQueries({ queryKey: ['config', 'object'] }),
    ]);
  const act = async (action: 'start' | 'stop' | 'restart') => {
    setBusy(true);
    setError(undefined);
    try {
      await integrations.operate(connection.id, action);
    } catch (failure) {
      setError(failure);
    }
    await refresh();
    setBusy(false);
  };
  const actions = [
    { id: 'start', enabled: stopped },
    { id: 'stop', enabled: !stopped },
    { id: 'restart', enabled: !stopped },
  ] as const;
  return (
    <ConfigPage
      accessEnded={accessEnded}
      path="/config/integrations"
      title={nameText(connection.name)}
      toolbar={
        <>
          {operate.allowed
            ? actions.map((action) => (
                <button
                  key={action.id}
                  type="button"
                  className={buttonClass}
                  disabled={busy || !action.enabled}
                  onClick={() => void act(action.id)}
                >
                  {t(`config.integrations.details.${action.id}`)}
                </button>
              ))
            : null}
          {edit.allowed ? (
            <DeleteConnection
              connection={connection}
              disabled={busy || connection.upgrading === true}
              onDelete={() => void deletion.run(connection.id)}
            />
          ) : null}
        </>
      }
    >
      <div className="flex flex-col gap-6 overflow-auto">
        {error === undefined ? null : <PageError error={error} />}
        {deletion.error === undefined ? null : <PageError error={deletion.error} />}
        <section aria-label={t('config.integrations.status.title')} data-testid="connection-status">
          <dl className="grid grid-cols-2 gap-3 md:grid-cols-4">
            <Fact label={t('config.integrations.status.state')}>
              <ConnectionStateMark state={status.state} testId="connection-state" />
            </Fact>
            <Fact label={t('config.integrations.status.reason')}>
              <span data-testid="connection-reason">
                {status.reason === null
                  ? t('config.integrations.status.noReason')
                  : texts.message(status.reason, connection.packageId)}
              </span>
            </Fact>
            <Fact label={t('config.integrations.status.since')}>{time(status.since)}</Fact>
            <Fact label={t('config.integrations.status.lastConnected')}>{time(status.lastConnectedAt)}</Fact>
            <Fact label={t('config.integrations.status.restarts')}>
              {formatNumber(status.restartCount, { culture })}
            </Fact>
            <Fact label={t('config.integrations.connections.type')}>{texts.typeName(connection.serverType)}</Fact>
            <Fact label={t('config.integrations.connections.package')}>
              <TabLink to={packageRoute({ id: connection.packageId, version: connection.packageVersion })}>
                {t('config.integrations.packages.nameAndVersion', {
                  name: texts.packageName(connection.packageId),
                  version: connection.packageVersion,
                })}
              </TabLink>
            </Fact>
            {counterNames.map((counter) => (
              <Fact key={counter} label={t(`config.integrations.counters.${counter}`)}>
                {counter === 'commandLatencyP95Ms'
                  ? t('config.integrations.counters.milliseconds', {
                      value: formatNumber(status.counters[counter], { culture, decimals: 0 }),
                    })
                  : formatNumber(status.counters[counter], { culture })}
              </Fact>
            ))}
          </dl>
        </section>
        <InventoryStatus connection={connection} />
        <StateTimeline connectionId={connection.id} status={status} />
        <UpgradeSection connection={connection} />
        <ConnectionDevices connection={connection} running={running} canEdit={edit.allowed} />
        {operate.allowed ? (
          <DiagnosticsSection connection={connection} running={running} onChanged={() => void refresh()} />
        ) : null}
        <ConnectionEditor key={connection.id} connection={connection} />
      </div>
    </ConfigPage>
  );
}
