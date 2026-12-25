import { useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import type { ConnectionRecord, UpgradePhase } from './integrationsApi.ts';
import { Fact } from './parts.tsx';
import { integrationKeys, useConnections, useIntegrationsApi } from './queries.ts';
import { UpgradeDialog } from './UpgradeDialog.tsx';
import { useUpgradeReason } from './upgradeText.ts';

const underWay: ReadonlySet<UpgradePhase> = new Set(['requested', 'switching', 'canary', 'rollingBack']);

/** How often an upgrade under way is read again. */
const upgradePollMs = 3_000;

/** The upgrade of one connection: what is available, the one under way or the last, and giving it up. */
export function UpgradeSection(props: { connection: ConnectionRecord }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const reason = useUpgradeReason();
  const api = useIntegrationsApi();
  const queryClient = useQueryClient();
  const connections = useConnections();
  const edit = usePermission('config.integrations.edit');
  const publish = usePermission('config.publish');
  const allowed = edit.allowed && publish.allowed;
  const [open, setOpen] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const { connection } = props;
  const upgrade = useQuery({
    queryKey: integrationKeys.upgrade(connection.id),
    queryFn: () => api.upgrade(connection.id),
    refetchInterval: (query) =>
      query.state.data != null && underWay.has(query.state.data.phase) ? upgradePollMs : false,
  });
  const latest = upgrade.data ?? undefined;
  const running = latest !== undefined && underWay.has(latest.phase);
  if (latest === undefined && connection.updateAvailable == null && upgrade.error === null) {
    return null;
  }
  const time = (at: string) => formatDateTime(at, { culture, timeZone, style: 'medium' });
  return (
    <section aria-label={t('config.integrations.upgrades.section')} className="flex flex-col gap-2 text-sm">
      <h2 className="text-base font-medium">{t('config.integrations.upgrades.section')}</h2>
      {upgrade.error === null ? null : <PageError error={upgrade.error} />}
      {latest === undefined ? null : (
        <dl className="flex flex-wrap gap-4" data-testid="upgrade-state">
          <Fact label={t('config.integrations.upgrades.versions')}>
            <span dir="ltr">
              {latest.fromVersion} → {latest.toVersion}
            </span>
          </Fact>
          <Fact label={t('config.integrations.upgrades.phase')}>
            {t(`config.integrations.upgrades.phases.${latest.phase}`)}
          </Fact>
          {latest.reason === null ? null : (
            <Fact label={t('config.integrations.status.reason')}>{reason(latest.reason, connection.packageId)}</Fact>
          )}
          {latest.eventsMissingSince === null ? null : (
            <Fact label={t('config.integrations.upgrades.eventsMissing')}>{time(latest.eventsMissingSince)}</Fact>
          )}
          {latest.instanceAbandoned ? (
            <Fact label={t('config.integrations.upgrades.instance')}>
              {t('config.integrations.upgrades.abandoned')}
            </Fact>
          ) : null}
        </dl>
      )}
      <div className="flex gap-2">
        {allowed && running ? (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setError(undefined);
              api
                .cancelUpgrade(connection.id)
                .then(() => queryClient.invalidateQueries({ queryKey: integrationKeys.upgrade(connection.id) }))
                .catch(setError);
            }}
          >
            {t('config.integrations.upgrades.cancel')}
          </button>
        ) : null}
        {allowed && !running && connection.updateAvailable != null ? (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setOpen(true);
            }}
          >
            {t('config.integrations.upgrades.upgradeTo', { version: connection.updateAvailable })}
          </button>
        ) : null}
      </div>
      {error === undefined ? null : <PageError error={error} />}
      {open ? (
        <UpgradeDialog
          connections={[connection]}
          all={connections.data ?? []}
          onClose={() => {
            setOpen(false);
          }}
        />
      ) : null}
    </section>
  );
}
