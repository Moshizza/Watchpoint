import { textArguments, useCulture } from '@watchpoint/i18n';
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

/** The reference that stands for a person whose name is not shown: never one that is personal data itself. */
function referenceOf(event: JournalEventDto): string | undefined {
  return referenceFields.find((f) => event.payload[f] !== undefined && !event.personalDataFields.includes(f));
}

/**
 * What the title can name (HIS §5 keeps no personal value in its arguments): the payload fields, and for a name that is
 * masked or was erased the reference of the person.
 */
function useTitleArgs() {
  const { t } = useOperationText();
  return (event: JournalEventDto): Record<string, unknown> => {
    const reference = referenceOf(event);
    const person =
      reference === undefined
        ? t('eventJournal.masked')
        : t('eventJournal.maskedPerson', { ref: text(event.payload[reference]) });
    const args: Record<string, unknown> = reference === undefined ? {} : { holderName: person };
    for (const [name, value] of Object.entries(event.payload)) {
      args[name] = event.masked && event.personalDataFields.includes(name) ? person : unwrap(value);
    }
    return { ...args, ...titleArgs(event) };
  };
}

/**
 * The event's title, translated with its payload arguments (UIO-U-090); device texts first, then the app's. An event may lack
 * a field that its title names: the `titlePlain` beside it does without (SCM §3.2), and without that text the value is "…".
 */
export function useEventTitle() {
  const { t } = useOperationText();
  const argsOf = useTitleArgs();
  return (event: JournalEventDto) => {
    const args = argsOf(event);
    const titled = (key: string, fallback: string) => {
      const lacking = textArguments(key).filter((name) => (args[name] ?? '') === '');
      const filled = { ...args, ...Object.fromEntries(lacking.map((name) => [name, '…'])) };
      const title = translateOr(t, key, fallback, filled);
      return lacking.length === 0 ? title : translateOr(t, `${key}Plain`, title, filled);
    };
    return titled(`types:${event.title.key}`, titled(event.title.key, event.kind));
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
    const reference = event.masked ? referenceOf(event) : undefined;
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
