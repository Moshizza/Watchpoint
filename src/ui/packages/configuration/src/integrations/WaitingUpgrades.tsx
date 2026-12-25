import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { PageError } from '../shared/ConfigPage.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { integrationKeys, isNotOffered, useIntegrationsApi } from './queries.ts';

/** Requested upgrades that wait for a second person, listed with the drafts that do (UIF §5.5). */
export function WaitingUpgrades() {
  const t = useT('app');
  const api = useIntegrationsApi();
  const view = usePermission('config.integrations.view');
  const batches = useQuery({ queryKey: integrationKeys.batches, queryFn: api.batches, enabled: view.allowed });
  const waiting = (batches.data ?? []).filter((batch) => batch.status === 'awaitingApproval');
  if (batches.error !== null && !isNotOffered(batches.error)) {
    return <PageError error={batches.error} />;
  }
  if (waiting.length === 0) {
    return null;
  }
  return (
    <section aria-label={t('config.integrations.upgrades.waiting')} className="flex flex-col gap-1 text-sm">
      <h2 className="text-base font-medium">{t('config.integrations.upgrades.waiting')}</h2>
      <ul data-testid="waiting-upgrades">
        {waiting.map((batch) => (
          <li key={batch.id}>
            <TabLink to={`/config/integrations/upgrades/${batch.id}`} className="underline">
              {t('config.integrations.upgrades.summary', { version: batch.toVersion, count: batch.items.length })}
            </TabLink>
          </li>
        ))}
      </ul>
    </section>
  );
}
