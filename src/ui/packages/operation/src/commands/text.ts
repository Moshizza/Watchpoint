import { useCulture, useT } from '@watchpoint/i18n';
import { formatWpValue, type WpValue } from '@watchpoint/model';
import { useCallback } from 'react';
import { commandKey, commandParameterKey, type CommandFailure } from './model.ts';

type Translate = (key: string, args?: Record<string, unknown>) => string;

/** True when i18next found no text: it answers the key itself, or `⟦key⟧` outside production. */
function missing(result: string, key: string): boolean {
  const bare = key.includes(':') ? key.slice(key.indexOf(':') + 1) : key;
  return result === key || result === bare || result.startsWith('⟦');
}

/** Translates `key`, or returns `fallback` when the key has no text (device type bundles may lack a key). */
export function translateOr(t: Translate, key: string, fallback: string, args?: Record<string, unknown>): string {
  const result = t(key, args);
  return missing(result, key) ? fallback : result;
}

/**
 * Command records keep failure arguments as text (CMD §4 CommandFailure): a number such as a plural's `count` arrives as `"2"`.
 * ICU picks a plural form only for a number, so plain decimal numbers (no leading zero) are turned back into numbers.
 */
export function numericArgs(args: Readonly<Record<string, unknown>>): Record<string, unknown> {
  return Object.fromEntries(
    Object.entries(args).map(([name, value]) => [
      name,
      typeof value === 'string' && /^-?(0|[1-9]\d*)(\.\d+)?$/.test(value) ? Number(value) : value,
    ]),
  );
}

type Field = Readonly<Record<string, unknown>>;
interface FieldHints {
  readonly enumLabels?: Readonly<Record<string, string>>;
}
/** What the schema says of how a field is shown. */
export const hintsOf = (field: Field | undefined): FieldHints => (field?.['x-wp-ui'] ?? {}) as FieldHints;

/**
 * The word for a value of a list: that of the schema, else of the parameter in the texts of the types, else of the property
 * with the same name (`doorMode.mode`).
 */
export function choiceText(
  t: Translate,
  command: string,
  parameter: string,
  field: Field | undefined,
  value: string,
): string {
  const own = commandParameterKey(command, parameter).replace(/\.name$/, `.values.${value}`);
  const [capability = ''] = command.split('.');
  const property = `types:capabilities.${capability}.properties.${parameter}.values.${value}`;
  return hintsOf(field).enumLabels?.[value] ?? translateOr(t, own, translateOr(t, property, value));
}

const kinds: Readonly<Record<string, WpValue['k']>> = {
  duration: 'dur',
  timestamp: 'ts',
  integer: 'int',
  number: 'dec',
};

/** `useT('app')` plus the helpers the command and event components share. */
export function useOperationText() {
  const t = useT('app');
  const { culture } = useCulture();
  const commandName = useCallback((command: string) => translateOr(t, commandKey(command), command), [t]);
  /** The failure's own message key (`errors.<code>` or `packages.<id>.<key>`), else the runtime's text for it, else its category. */
  const failureText = useCallback(
    (failure: CommandFailure | null) => {
      if (failure === null) {
        return '';
      }
      const key = failure.messageKey.startsWith('errors.')
        ? `errors:${failure.messageKey.slice('errors.'.length)}`
        : `types:${failure.messageKey}`;
      const args = numericArgs(failure.args);
      // The runtime of the connections answers as if it were the connector (`packages.<id>.deadlineExceeded`): its texts are the application's.
      const runtime = `config.integrations.reasons.${failure.messageKey.split('.').at(-1) ?? ''}`;
      const unknown = t('commands.failure.unknown', { category: failure.category });
      return translateOr(t, key, key.startsWith('types:') ? translateOr(t, runtime, unknown, args) : unknown, args);
    },
    [t],
  );
  /** The translated problem of a refused request (`errors:<code>` with its arguments). */
  const errorText = useCallback(
    (error: { code: string; args?: Readonly<Record<string, unknown>> } | null | undefined) =>
      error == null ? '' : translateOr(t, `errors:${error.code}`, error.code, { ...error.args }),
    [t],
  );
  /** An argument as the form words it; `field` is its schema. */
  const argumentText = useCallback(
    (command: string, parameter: string, field: Field | undefined, value: unknown) => {
      if (typeof value === 'boolean') {
        return t(value ? 'commands.yes' : 'commands.no');
      }
      if (typeof value === 'string' && Array.isArray(field?.['enum'])) {
        return choiceText(t, command, parameter, field, value);
      }
      const kind = kinds[typeof field?.['type'] === 'string' ? field['type'] : ''];
      if (kind !== undefined && (typeof value === 'string' || typeof value === 'number')) {
        return formatWpValue({ k: kind, v: value } as WpValue, undefined, culture);
      }
      return typeof value === 'string' ? value : JSON.stringify(value);
    },
    [t, culture],
  );
  return { t, commandName, failureText, errorText, argumentText };
}
