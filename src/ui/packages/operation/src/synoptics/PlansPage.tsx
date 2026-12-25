import { useQuery } from '@tanstack/react-query';
import { useApiClient } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { useLiveSubscription } from '@watchpoint/live';
import { ErrorView } from '@watchpoint/ui';
import { useState } from 'react';
import { useErrorText } from '../shared/errors.ts';
import type { Page } from '../shared/queries.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { pick, type Text } from './document.ts';

interface PlanRow {
  id: string;
  name: Text;
}

/** `/synoptics`: the plans the caller may open. The server decides which; the list is read again when the topic speaks. */
export function PlansPage() {
  const t = useT('app');
  const api = useApiClient();
  const { culture } = useCulture();
  const errorText = useErrorText();
  const [reading, setReading] = useState(0);
  const again = () => {
    setReading((n) => n + 1);
  };
  useLiveSubscription('synoptics', {}, { onSnapshot: again, onDelta: again, onResync: again });
  const plans = useQuery({
    queryKey: ['synoptics', reading],
    // Every page of the list: no plan is left out.
    queryFn: async () => {
      const items: PlanRow[] = [];
      let cursor: string | null = null;
      do {
        const after: string = cursor === null ? '' : `&cursor=${encodeURIComponent(cursor)}`;
        const page = (await api.request('GET', `/api/v1/synoptics?limit=200${after}`)) as Page<PlanRow>;
        items.push(...page.items);
        cursor = page.nextCursor;
      } while (cursor !== null);
      return items;
    },
    gcTime: 0,
    staleTime: Infinity,
  });

  if (plans.error !== null) {
    return <ErrorView title={errorText(plans.error).title} />;
  }
  const rows = plans.data;
  return (
    <section className="flex flex-col gap-2 p-4" aria-labelledby="plans-title">
      <h1 id="plans-title" className="text-lg font-semibold">
        {t('synoptics.title')}
      </h1>
      {rows === undefined ? (
        <p role="status">{t('synoptics.loading')}</p>
      ) : rows.length === 0 ? (
        <p>{t('synoptics.none')}</p>
      ) : (
        <ul>
          {rows.map((row) => (
            <li key={row.id}>
              <TabLink to={`/synoptics/${row.id}`} className="text-wp-accent hover:underline">
                {pick(row.name, culture)}
              </TabLink>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
