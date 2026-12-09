import { useCulture } from '@watchpoint/i18n';
import { StateBadge, type OverallState } from '@watchpoint/ui';
import { translateOr, useOperationText } from '../commands/text.ts';
import { titleArgs, unwrap, type EventSeverity, type JournalEventDto } from './model.ts';

const badge: Record<EventSeverity, OverallState> = {
  unknown: 'unknown',
  normal: 'normal',
  normalActive: 'normal-active',
  warning: 'warning',
  offline: 'offline',
  fault: 'fault',
  alarm: 'alarm',
};

/** Payload fields that name the person's reference, shown when the person's name is masked (UIO §11). */
const referenceFields = ['personRef', 'cardholderRef', 'holderRef', 'ref'];

function text(value: unknown): string {
  const inner = unwrap(value);
  return typeof inner === 'string' ? inner : JSON.stringify(inner);
}

/** The event's title, translated with its payload arguments (UIO-U-090); device texts first, then the app's. */
export function useEventTitle() {
  const { t } = useOperationText();
  return (event: JournalEventDto) => {
    const args = titleArgs(event);
    return translateOr(t, `types:${event.title.key}`, translateOr(t, event.title.key, event.kind, args), args);
  };
}

/**
 * The details column: payload fields; personal fields are never shown when masked (the server already replaced them;
 * the UI never un-masks): "Cardholder #ref" when a reference is in the payload, otherwise "Personal data hidden".
 */
export function useEventDetails() {
  const { t } = useOperationText();
  return (event: JournalEventDto) => {
    const personal = new Set(event.personalDataFields);
    // A reference that is not itself personal data stands in for the masked name.
    const reference = event.masked
      ? referenceFields.find((f) => event.payload[f] !== undefined && !personal.has(f))
      : undefined;
    const parts: string[] = [];
    let hidden = false;
    for (const [name, value] of Object.entries(event.payload)) {
      if (event.masked && personal.has(name)) {
        hidden = true;
      } else if (name !== reference) {
        parts.push(`${name}: ${text(value)}`);
      }
    }
    if (hidden) {
      parts.unshift(
        reference === undefined
          ? t('eventJournal.masked')
          : t('eventJournal.maskedPerson', { ref: text(event.payload[reference]) }),
      );
    } else if (reference !== undefined) {
      parts.push(`${reference}: ${text(event.payload[reference])}`);
    }
    return parts.join(' · ');
  };
}

export function EventRow({ event }: { event: JournalEventDto }) {
  const { t } = useOperationText();
  const { culture } = useCulture();
  const title = useEventTitle();
  const details = useEventDetails();
  const shown = event.sourceTime ?? event.receivedTime;
  const received = new Date(event.receivedTime).toLocaleString(culture);
  return (
    <tr data-testid="event-row" data-event={event.id} data-severity={event.severity}>
      <td>
        <time dateTime={shown} data-testid="event-time" title={t('eventJournal.receivedAt', { time: received })}>
          {new Date(shown).toLocaleString(culture)}
        </time>
      </td>
      <td>
        <StateBadge state={badge[event.severity] ?? 'unknown'} showText={false} />
      </td>
      <td>{event.source?.displayName ?? (event.source === null ? t('eventJournal.system') : event.source.entityId)}</td>
      <td data-testid="event-title">{title(event)}</td>
      <td title={event.source?.locationNames.join(' / ')}>{event.source?.locationNames.slice(-2).join(' / ') ?? ''}</td>
      <td data-testid="event-details">{details(event)}</td>
    </tr>
  );
}
