import { useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useOperation } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { useParams } from 'react-router';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { useNameText } from '../registry/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import type { UpgradeBatch, UpgradeChange } from './integrationsApi.ts';
import { Fact, IntegrationTabs } from './parts.tsx';
import { integrationKeys, useConnections, useIntegrationsApi } from './queries.ts';
import { SettingsChange } from './SettingsChange.tsx';
import { useIntegrationTexts } from './texts.ts';
import { useUpgradeReason } from './upgradeText.ts';

/** How often batches that still move are read again. */
const batchPollMs = 3_000;

const open = (batch: UpgradeBatch) => batch.status === 'running' || batch.status === 'awaitingApproval';

/** Names and packages of connections: from the connections where they may be read, else from a request's changes. */
function useShown(changes: readonly UpgradeChange[] = []) {
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const nameText = useNameText();
  const view = usePermission('config.integrations.view');
  const connections = useConnections({ enabled: view.allowed });
  const find = (id: string) =>
    connections.data?.find((c) => c.id === id) ?? changes.find((change) => change.connectionId === id);
  return {
    view: view.allowed,
    find,
    name: (id: string) => {
      const connection = find(id);
      return connection === undefined ? id : nameText(connection.name);
    },
    time: (at: string) => formatDateTime(at, { culture, timeZone, style: 'medium' }),
  };
}

/** `/config/integrations/upgrades`: bulk upgrades and requests, newest first. */
export function UpgradesPage() {
  const t = useT('app');
  const api = useIntegrationsApi();
  const shown = useShown();
  const reason = useUpgradeReason();
  const batches = useQuery({
    queryKey: integrationKeys.batches,
    queryFn: api.batches,
    refetchInterval: (query) => (query.state.data?.some(open) === true ? batchPollMs : false),
  });
  return (
    <ConfigPage
      path="/config/integrations"
      title={t('config.integrations.upgrades.title')}
      error={batches.error ?? undefined}
    >
      <IntegrationTabs current="upgrades" />
      {batches.data?.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.upgrades.none')}</p>
      ) : null}
      <ul className="flex flex-col gap-2 text-sm" data-testid="upgrade-batches">
        {(batches.data ?? []).map((batch) => (
          <li key={batch.id} className="flex flex-wrap items-center gap-3">
            <TabLink to={`/config/integrations/upgrades/${batch.id}`} className="underline">
              {t('config.integrations.upgrades.summary', {
                version: batch.toVersion,
                count: batch.items.length,
              })}
            </TabLink>
            <span>{t(`config.integrations.upgrades.statuses.${batch.status}`)}</span>
            {batch.stoppedAt === null ? null : (
              <span>
                {t('config.integrations.upgrades.stoppedAt', { name: shown.name(batch.stoppedAt) })}{' '}
                {reason(batch.reason, shown.find(batch.stoppedAt)?.packageId)}
              </span>
            )}
            <span className="text-wp-text-muted">{shown.time(batch.requestedAt)}</span>
          </li>
        ))}
      </ul>
    </ConfigPage>
  );
}

/** What one connection of a request would get, as the server checks it now. */
function Change(props: { change: UpgradeChange; name: string; packageId: string; serverType: string }) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const { change } = props;
  return (
    <div className="flex flex-col gap-1" data-testid="upgrade-change">
      <h3 className="font-medium">{props.name}</h3>
      {change.changedSinceRequest ? <p role="alert">{t('config.integrations.upgrades.changedSinceRequest')}</p> : null}
      {change.next === null ? (
        <p role="alert">{texts.problem(props.packageId, change.problem ?? '', {})}</p>
      ) : (
        <SettingsChange before={change.current} after={change.next} />
      )}
      {change.newSecrets.map((field) => (
        <p key={field}>
          {t('config.integrations.upgrades.newSecret', {
            field: texts.secretLabel(props.packageId, props.serverType, field),
          })}
        </p>
      ))}
    </div>
  );
}

/** `/config/integrations/upgrades/:id`: one batch; for a request, what the second person approves. */
export function BatchPage() {
  const id = useParams()['id'] ?? '';
  const t = useT('app');
  const api = useIntegrationsApi();
  const queryClient = useQueryClient();
  const { auth } = useOperation();
  const reason = useUpgradeReason();
  const approve = usePermission('config.approve');
  const edit = usePermission('config.integrations.edit');
  const publish = usePermission('config.publish');
  const [rejecting, setRejecting] = useState(false);
  const [why, setWhy] = useState('');
  const [error, setError] = useState<unknown>(undefined);
  const query = useQuery({
    queryKey: integrationKeys.batch(id),
    queryFn: () => api.batch(id),
    refetchInterval: (q) => (q.state.data !== undefined && open(q.state.data) ? batchPollMs : false),
  });
  const batch = query.data;
  const shown = useShown(batch?.changes ?? undefined);
  const act = async (action: () => Promise<unknown>) => {
    setError(undefined);
    try {
      await action();
    } catch (failure) {
      setError(failure);
    }
    await queryClient.invalidateQueries({ queryKey: integrationKeys.batches });
  };
  const mine = batch?.requestedBy === auth.session?.user?.id;
  const waiting = batch?.status === 'awaitingApproval';
  return (
    <ConfigPage
      // Who only approves reaches this page from the drafts.
      path={shown.view ? '/config/integrations' : '/config/drafts'}
      title={
        batch === undefined
          ? t('config.integrations.upgrades.title')
          : t('config.integrations.upgrades.summary', { version: batch.toVersion, count: batch.items.length })
      }
      error={query.error ?? undefined}
    >
      {shown.view ? <IntegrationTabs current="upgrades" /> : null}
      {batch === undefined ? null : (
        <div className="flex flex-col gap-3 text-sm">
          <dl className="flex flex-wrap gap-4">
            <Fact label={t('config.integrations.status.state')}>
              {t(`config.integrations.upgrades.statuses.${batch.status}`)}
            </Fact>
            <Fact label={t('config.integrations.upgrades.requestedBy')}>
              {batch.requestedByName ?? batch.requestedBy}
            </Fact>
            <Fact label={t('config.integrations.upgrades.requestedAt')}>{shown.time(batch.requestedAt)}</Fact>
            {waiting && batch.expiresAt !== null ? (
              <Fact label={t('config.integrations.upgrades.expiresAt')}>{shown.time(batch.expiresAt)}</Fact>
            ) : null}
            {batch.status === 'running' && batch.nextAt !== null ? (
              <Fact label={t('config.integrations.upgrades.nextAt')}>{shown.time(batch.nextAt)}</Fact>
            ) : null}
            {batch.stoppedAt === null ? null : (
              <Fact label={t('config.integrations.upgrades.stopped')}>{shown.name(batch.stoppedAt)}</Fact>
            )}
            {batch.reason === null ? null : (
              <Fact label={t('config.integrations.status.reason')}>
                {reason(batch.reason, shown.find(batch.stoppedAt ?? '')?.packageId)}
              </Fact>
            )}
          </dl>
          <ul data-testid="batch-items">
            {batch.items.map((item) => (
              <li key={item.connectionId} className="flex gap-3">
                {shown.view ? (
                  <TabLink to={`/config/integrations/connections/${item.connectionId}`} className="underline">
                    {shown.name(item.connectionId)}
                  </TabLink>
                ) : (
                  <span>{shown.name(item.connectionId)}</span>
                )}
                <span>{t(`config.integrations.upgrades.items.${item.status}`)}</span>
              </li>
            ))}
          </ul>
          {(batch.changes ?? []).map((change) => (
            <Change
              key={change.connectionId}
              change={change}
              name={shown.name(change.connectionId)}
              packageId={shown.find(change.connectionId)?.packageId ?? ''}
              serverType={shown.find(change.connectionId)?.serverType ?? ''}
            />
          ))}
          {error === undefined ? null : <PageError error={error} />}
          <div className="flex gap-2">
            {waiting && approve.allowed ? (
              mine ? (
                <p className="text-wp-text-muted">{t('config.approval.own')}</p>
              ) : (
                <>
                  <button
                    type="button"
                    className={primaryButtonClass}
                    onClick={() => void act(() => api.approveBatch(id))}
                  >
                    {t('config.approval.approve')}
                  </button>
                  <button
                    type="button"
                    className={buttonClass}
                    onClick={() => {
                      setRejecting(true);
                    }}
                  >
                    {t('config.approval.reject')}
                  </button>
                </>
              )
            ) : null}
            {open(batch) && edit.allowed && publish.allowed ? (
              <button type="button" className={buttonClass} onClick={() => void act(() => api.cancelBatch(id))}>
                {t('config.integrations.upgrades.cancelBatch')}
              </button>
            ) : null}
          </div>
        </div>
      )}
      <ConfirmDialog
        open={rejecting}
        onOpenChange={setRejecting}
        onConfirm={() => void act(() => api.rejectBatch(id, why.trim()))}
        title={t('config.integrations.upgrades.rejectTitle')}
        description={t('config.integrations.upgrades.rejectText')}
        confirmLabel={t('config.approval.reject')}
        confirmDisabled={why.trim() === ''}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('config.approval.reason')}
          <textarea
            value={why}
            onChange={(event) => {
              setWhy(event.target.value);
            }}
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          />
        </label>
      </ConfirmDialog>
    </ConfigPage>
  );
}
