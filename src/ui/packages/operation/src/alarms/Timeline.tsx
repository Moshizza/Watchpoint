import { useMemo } from 'react';
import { translateOr } from '../commands/text.ts';
import { useAlarms } from './AlarmsContext.tsx';
import type { TimelineEntry } from './hooks.ts';
import { useAlarmText } from './text.ts';

const field = (body: Record<string, unknown> | null, name: string): string | undefined => {
  const value = body?.[name];
  return value === undefined || value === null || value === '' ? undefined : String(value);
};

/** Payload fields of the event that raised the alarm; personal fields stay hidden when the server masked them. */
function Payload({ body }: { body: Record<string, unknown> | null }) {
  const { t } = useAlarmText();
  const payload = body?.['payload'];
  if (payload === null || typeof payload !== 'object') {
    return null;
  }
  const masked = body?.['masked'] === true;
  const personal = new Set(Array.isArray(body?.['personalDataFields']) ? (body['personalDataFields'] as string[]) : []);
  const parts = Object.entries(payload as Record<string, unknown>).map(([name, value]) =>
    masked && personal.has(name) ? `${name}: ${t('alarms.details.personalHidden')}` : `${name}: ${String(value)}`,
  );
  return parts.length === 0 ? null : (
    <span className="text-xs text-wp-text-muted" data-testid="timeline-payload">
      {parts.join(' · ')}
    </span>
  );
}

function Entry({ entry, stepLabel }: { entry: TimelineEntry; stepLabel(id: string): string }) {
  const { t, time } = useAlarmText();
  const { siteZone } = useAlarms();
  const short = entry.kind.startsWith('alarm.') ? entry.kind.slice('alarm.'.length) : entry.kind;
  const label = translateOr(t, `alarms.timeline.kinds.${short}`, entry.kind);
  const body = entry.body;
  const workstation = entry.actorWorkstationName ?? undefined;
  let detail: string | undefined;
  switch (short) {
    case 'commented':
      detail = field(body, 'text');
      break;
    case 'transferred':
      detail = field(body, 'message');
      break;
    case 'shelved':
      detail = field(body, 'reason');
      break;
    case 'closed':
      detail = field(body, 'report');
      break;
    case 'escalated':
      detail = t('alarms.timeline.escalatedTo', { level: field(body, 'level') ?? '?' });
      break;
    case 'procedureAnswered': {
      const step = field(body, 'step');
      detail =
        step === undefined
          ? undefined
          : t('alarms.timeline.answer', { step: stepLabel(step), value: field(body, 'answer') ?? '' });
      break;
    }
    default:
      detail = undefined;
  }
  return (
    <li className="flex flex-col border-s-2 border-wp-border ps-2" data-testid="timeline-entry" data-kind={entry.kind}>
      <span className="text-xs text-wp-text-muted">
        <time dateTime={entry.time}>{time(entry.time, siteZone)}</time>
        {entry.actorUser === null
          ? null
          : ` · ${t('alarms.timeline.by', { name: entry.actorUserName ?? t('alarms.unknownUser') })}`}
        {workstation === undefined
          ? null
          : ` · ${t(entry.actorWorkstationVerified === true ? 'alarms.timeline.workstation' : 'alarms.timeline.workstationUnverified', { name: workstation })}`}
      </span>
      <span className="text-sm font-medium">{label}</span>
      {detail === undefined ? null : (
        <span className="whitespace-pre-wrap text-sm" data-testid="timeline-detail">
          {detail}
        </span>
      )}
      {short === 'raised' ? <Payload body={body} /> : null}
    </li>
  );
}

/** The alarm's history, oldest first (UIO §8): transitions, comments, answers, escalations, actions, notifications. */
export function Timeline({ entries, stepLabel }: { entries: readonly TimelineEntry[]; stepLabel(id: string): string }) {
  const { t } = useAlarmText();
  const ordered = useMemo(
    () => [...entries].sort((a, b) => (a.time < b.time ? -1 : a.time > b.time ? 1 : 0)),
    [entries],
  );
  return (
    <section aria-label={t('alarms.timeline.title')} className="flex flex-col gap-1">
      <h3 className="text-sm font-semibold">{t('alarms.timeline.title')}</h3>
      {ordered.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('alarms.timeline.empty')}</p>
      ) : (
        <ol className="flex flex-col gap-2" data-testid="alarm-timeline">
          {ordered.map((entry) => (
            <Entry key={`${entry.recordId}-${entry.kind}`} entry={entry} stepLabel={stepLabel} />
          ))}
        </ol>
      )}
    </section>
  );
}
