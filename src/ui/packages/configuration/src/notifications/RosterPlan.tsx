import { useQuery } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useOperation } from '@watchpoint/operation';
import { Button, buttonStyle, Radio } from '@watchpoint/ui';
import { TriangleAlert } from 'lucide-react';
import { useState } from 'react';
import { useParams } from 'react-router';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import {
  firstWeekday,
  movePlan,
  planRange,
  rosterObjectType,
  rostersApi,
  rostersPath,
  todayIn,
  type DutyPerson,
  type DutySpan,
  type PlanView,
} from './rosters.ts';

/** Latin digits in Arabic, as everywhere (UIC §8). */
const base = (culture: string) => (culture === 'ar' ? 'ar-u-nu-latn' : culture);

/** The names of people, each with a word when no message can reach them. */
export function People(props: { people: readonly DutyPerson[] }) {
  const t = useT('app');
  return (
    <>
      {props.people.map((person, index) => (
        <span key={`${person.kind}:${person.id ?? ''}:${String(index)}`}>
          {index === 0 ? '' : ', '}
          <bdi>{person.name ?? t('reportPages.unknown')}</bdi>
          {person.reachable ? null : ` (${t('config.notifications.rosters.unreachable')})`}
        </span>
      ))}
    </>
  );
}

function Span(props: { span: DutySpan; whole: boolean; time(at: string): string }) {
  const t = useT('app');
  const { span } = props;
  return (
    <li
      data-gap={span.usesFallback}
      className={`rounded px-1 ${span.usesFallback ? 'border border-dashed border-wp-control' : 'bg-wp-surface-raised'}`}
    >
      <span className="block text-xs text-wp-text-muted">
        {props.whole
          ? t('config.notifications.rosters.allDay')
          : t('config.notifications.rosters.hours', { from: props.time(span.from), to: props.time(span.to) })}
      </span>
      <People people={span.onDuty} />
      {span.usesFallback ? (
        <span className="flex items-start gap-1 font-semibold">
          <TriangleAlert className="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
          <span>{t('config.notifications.rosters.onlyFallback')}</span>
        </span>
      ) : null}
    </li>
  );
}

/** `/config/notifications/rosters/:id/plan` (UIF §9.1): who is on duty in a week or month, with the gaps. */
export function RosterPlanPage() {
  const t = useT('app');
  const { api } = useOperation();
  const { culture } = useCulture();
  const id = useParams()['id'] ?? '';
  const canEdit = usePermission(configPermissions.notificationsEdit).allowed;
  const allowed = usePermission(configPermissions.notificationsView).allowed;
  const userZone = useUserTimeZone();
  const [view, setView] = useState<PlanView>('month');
  const [day, setDay] = useState(() => todayIn(userZone));
  const { from, to } = planRange(view, day, firstWeekday(culture));
  const roster = useQuery({
    queryKey: ['notifications', 'rosters', id],
    queryFn: () => rosterObjectType.read(api, id),
    enabled: allowed,
  });
  const plan = useQuery({
    queryKey: ['notifications', 'rosters', id, 'plan', from, to],
    queryFn: () => rostersApi(api).plan(id, from, to),
    enabled: allowed,
    refetchOnMount: 'always',
  });
  const format = (date: string, options: Intl.DateTimeFormatOptions) =>
    new Intl.DateTimeFormat(base(culture), { timeZone: 'UTC', ...options }).format(new Date(`${date}T00:00:00Z`));
  const time = (at: string) =>
    new Intl.DateTimeFormat(base(culture), { timeStyle: 'short', timeZone: plan.data?.timeZone }).format(new Date(at));
  const long = (date: string) => format(date, { weekday: 'long', day: 'numeric', month: 'long' });
  const name = roster.data === undefined ? undefined : rosterObjectType.label?.(roster.data.content);
  const today = plan.data === undefined ? undefined : todayIn(plan.data.timeZone);
  return (
    <ConfigPage
      path={rostersPath}
      title={name === undefined ? t('config.notifications.roster') : t('config.notifications.rosters.planOf', { name })}
      error={plan.error ?? roster.error ?? undefined}
      toolbar={
        <TabLink to={`${rostersPath}/${id}`} className={buttonStyle()}>
          {t('config.notifications.rosters.open')}
        </TabLink>
      }
    >
      <div className="flex flex-wrap items-center gap-2 text-sm">
        {(['previous', 'today', 'next'] as const).map((step) => (
          <Button
            key={step}

            size="sm"
            onClick={() => {
              setDay(
                step === 'today'
                  ? todayIn(plan.data?.timeZone ?? userZone)
                  : movePlan(view, day, step === 'next' ? 1 : -1),
              );
            }}
          >
            {t(`config.notifications.rosters.${step}`)}
          </Button>
        ))}
        <h2 className="flex-1 text-base font-semibold" aria-live="polite">
          {view === 'month'
            ? format(day, { month: 'long', year: 'numeric' })
            : t('config.notifications.rosters.weekFrom', { day: format(from, { dateStyle: 'long' }) })}
        </h2>
        <fieldset className="flex gap-2">
          <legend className="sr-only">{t('config.notifications.rosters.view')}</legend>
          {(['week', 'month'] as const).map((option) => (
            <Radio
              key={option}

              name="plan-view"
              checked={view === option}
              onChange={() => {
                setView(option);
              }}
            >
              {t(`config.notifications.rosters.${option}`)}
            </Radio>
          ))}
        </fieldset>
      </div>
      {plan.data === undefined ? null : (
        <>
          <p className="text-sm text-wp-text-muted">
            {t('config.notifications.rosters.zoneNote', { zone: plan.data.timeZone })}{' '}
            {t('config.notifications.rosters.fallback')}: <People people={plan.data.fallback} />
          </p>
          <ol
            data-testid="plan"
            className={view === 'month' ? 'grid grid-cols-7 gap-1 text-xs' : 'flex flex-col gap-2 text-sm'}
          >
            {plan.data.days.map(({ date, spans }) => (
              <li
                key={date}
                data-testid={`day-${date}`}
                {...(date === today ? { 'aria-current': 'date' as const } : {})}
                className={`flex min-w-0 flex-col gap-1 rounded border p-1 break-words ${date === today ? 'border-wp-text' : 'border-wp-border'} ${view === 'month' && date.slice(0, 7) !== day.slice(0, 7) ? 'opacity-60' : ''}`}
              >
                <span className="flex flex-wrap items-center justify-between gap-1">
                  <time dateTime={date} aria-label={long(date)} className="font-medium">
                    {view === 'month' ? format(date, { weekday: 'short', day: 'numeric' }) : long(date)}
                  </time>
                  {canEdit ? (
                    <TabLink
                      to={`${rostersPath}/${id}?swap=${date}`}
                      className="underline"
                      aria-label={t('config.notifications.rosters.swapOn', { day: long(date) })}
                    >
                      {t('config.notifications.rosters.swap')}
                    </TabLink>
                  ) : null}
                </span>
                <ul className="flex flex-col gap-1">
                  {spans.map((span) => (
                    <Span key={span.from} span={span} whole={spans.length === 1} time={time} />
                  ))}
                </ul>
              </li>
            ))}
          </ol>
        </>
      )}
    </ConfigPage>
  );
}
