import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { Card } from '@watchpoint/ui';
import { PageError } from '../shared/ConfigPage.tsx';
import { integrationKeys, isNotOffered, useIntegrationsApi } from './queries.ts';

/** Requested upgrades that wait for a second person, listed with the drafts that do (UIF §5.5). */
export function WaitingUpgrades() {
  const t = useT('app');
  const api = useIntegrationsApi();
  // The server answers who approves but does not view integrations with the requests that are theirs.
  const batches = useQuery({ queryKey: integrationKeys.batches, queryFn: api.batches });
  const waiting = (batches.data ?? []).filter((batch) => batch.status === 'awaitingApproval');
  if (batches.error !== null && !isNotOffered(batches.error)) {
    return <PageError error={batches.error} />;
  }
  if (waiting.length === 0) {
    return null;
  }
  return (
    <Card title={t('config.integrations.upgrades.waiting')}>
      <ul data-testid="waiting-upgrades">
        {waiting.map((batch) => (
          <li key={batch.id}>
            <TabLink to={`/config/integrations/upgrades/${batch.id}`} className="underline">
              {t('config.integrations.upgrades.summary', { version: batch.toVersion, count: batch.items.length })}
            </TabLink>
          </li>
        ))}
      </ul>
    </Card>
  );
}
