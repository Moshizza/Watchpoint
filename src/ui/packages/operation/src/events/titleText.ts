import { textArguments } from '@watchpoint/i18n';
import { translateOr } from '../commands/text.ts';
import type { JournalEventDto } from './model.ts';

/**
 * The title of an event with its arguments; device texts first, then the app's. An event may lack a field that its title names:
 * the `titlePlain` beside it does without (SCM §3.2). A package from before that text has the name of the event type, and
 * without a name the value is "…".
 */
export function titleText(
  t: (key: string, args?: Record<string, unknown>) => string,
  event: JournalEventDto,
  args: Readonly<Record<string, unknown>>,
): string {
  const titled = (key: string, fallback: string) => {
    const lacking = textArguments(key).filter((name) => (args[name] ?? '') === '');
    if (lacking.length === 0) {
      return translateOr(t, key, fallback, { ...args });
    }
    const filled = { ...args, ...Object.fromEntries(lacking.map((name) => [name, '…'])) };
    const name = translateOr(t, key.replace(/\.title$/, '.name'), translateOr(t, key, fallback, filled));
    return translateOr(t, `${key}Plain`, name, filled);
  };
  return titled(`types:${event.title.key}`, titled(event.title.key, event.kind));
}
