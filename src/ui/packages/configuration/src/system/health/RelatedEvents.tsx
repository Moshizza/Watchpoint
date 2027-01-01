import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useErrorText, useEventTitle, useOperation } from '@watchpoint/operation';
import { Message } from '@watchpoint/ui';
import { useMemo } from 'react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { healthApi } from './healthApi.ts';

const days = 7;

/** The most events listed. */
const mostShown = 20;

/** The `health.*` system events of one item over the last week, newest first (HLT §9). */
export function RelatedEvents(props: { item: string }) {
  const t = useT('app');
  const errorText = useErrorText();
  const title = useEventTitle();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const events = useQuery({
    queryKey: ['health', 'events', props.item],
    queryFn: () => {
      const to = new Date();
      return health.events(new Date(to.getTime() - days * 86_400_000).toISOString(), to.toISOString());
    },
    retry: false,
  });
  // Without the right to the journal the section is simply not there.
  if (events.isPending || (events.error instanceof ApiError && events.error.status === 403)) {
    return null;
  }
  const own = (events.data?.items ?? []).filter((event) => event.payload['item'] === props.item);
  const related = own.slice(0, mostShown);
  const older = events.data?.nextCursor != null || own.length > related.length;
  return (
    <section aria-labelledby="health-events" className="flex flex-col gap-1" data-testid="health-events">
      <h3 id="health-events" className="font-semibold">
        {t('health.ui.events')}
      </h3>
      {events.error !== null ? (
        <Message tone="error">{errorText(events.error).title}</Message>
      ) : related.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('health.ui.noEvents')}</p>
      ) : (
        <ul className="flex flex-col gap-1 text-sm">
          {related.map((event) => (
            <li key={event.id} data-testid="health-event" className="flex gap-3">
              <time dateTime={event.receivedTime} className="text-wp-text-muted">
                {formatDateTime(event.receivedTime, { culture, timeZone, style: 'short' })}
              </time>
              <span>{title(event)}</span>
            </li>
          ))}
        </ul>
      )}
      {older ? <p className="text-sm text-wp-text-muted">{t('health.ui.olderEvents')}</p> : null}
    </section>
  );
}
