import { useMemo } from 'react';
import { translateOr } from '../commands/text.ts';
import { useAlarms } from './AlarmsContext.tsx';
import { AttachedFiles } from './files.tsx';
import type { TimelineEntry } from './hooks.ts';
import { useAlarmText } from './text.ts';

const field = (body: Record<string, unknown> | null, name: string): string | undefined => {
  const value = body?.[name];
  return value === undefined || value === null || value === '' ? undefined : String(value);
};

/** What a transition says beyond the state after it: the server puts it under `detail`; other entries are the body itself. */
const detailOf = (body: Record<string, unknown> | null): Record<string, unknown> | null => {
  const detail = body?.['detail'];
  return detail !== null && typeof detail === 'object' ? (detail as Record<string, unknown>) : body;
};

const channelKeys: Record<string, string> = { email: 'email', sms: 'sms', webhook: 'webhook', push: 'push' };
const statusKeys: Record<string, string> = {
  sent: 'sent',
  delivered: 'delivered',
  failed: 'failed',
  nobodyReached: 'nobodyReached',
  held: 'held',
};
const reasonKeys: Record<string, string> = {
  noRecipient: 'noRecipient',
  noAddress: 'noAddress',
  noChannel: 'noChannel',
  notDelivered: 'notDelivered',
  quota: 'quota',
  'notifications.quota.exceeded': 'quota',
};

/** The files of a comment, or the photo of an answer. */
const filesOf = (body: Record<string, unknown> | null): string[] => {
  const files = body?.['attachments'];
  return Array.isArray(files) ? files.filter((id): id is string => typeof id === 'string') : [];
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
  let label = translateOr(t, `alarms.timeline.kinds.${short}`, entry.kind);
  const body = detailOf(entry.body);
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
    case 'actionExecuted': {
      // Records before it do not say how many.
      const done = detailOf(body);
      const sessions = field(done, 'sessions');
      detail =
        field(done, 'kind') === 'popup' && sessions !== undefined
          ? t('alarms.timeline.popup', { count: Number(sessions) })
          : undefined;
      break;
    }
    case 'escalated':
      detail = t('alarms.timeline.escalatedTo', { level: field(body, 'level') ?? '?' });
      break;
    case 'procedureAnswered': {
      const step = field(body, 'step');
      // The photo itself is shown below.
      detail =
        step === undefined
          ? undefined
          : filesOf(body).length > 0
            ? stepLabel(step)
            : t('alarms.timeline.answer', { step: stepLabel(step), value: field(body, 'answer') ?? '' });
      break;
    }
    case 'notificationStatus': {
      const status = statusKeys[field(body, 'status') ?? ''];
      if (status !== undefined) {
        label = t(`alarms.timeline.notification.${status}`);
      }
      const reasonKey = reasonKeys[field(body, 'error') ?? ''];
      const reason = reasonKey === undefined ? undefined : t(`alarms.timeline.notification.reasons.${reasonKey}`);
      if (status === 'nobodyReached') {
        detail = reason;
      } else {
        const channel = channelKeys[field(body, 'channel') ?? ''];
        detail = [
          field(body, 'recipientLabel'),
          channel === undefined ? undefined : t(`alarms.timeline.notification.channels.${channel}`),
          reason,
        ]
          .filter((part) => part !== undefined)
          .join(' · ');
      }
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
      {short === 'commented' || short === 'procedureAnswered' ? <AttachedFiles ids={filesOf(body)} /> : null}
      {short === 'raised' ? <Payload body={entry.body} /> : null}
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
