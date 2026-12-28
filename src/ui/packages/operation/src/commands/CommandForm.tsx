import { SchemaForm, type JSONSchema, type JSONSchemaProperty } from '@watchpoint/ui';
import { useMemo } from 'react';
import { commandParameterKey, type AvailableCommand } from './model.ts';
import { choiceText, hintsOf, translateOr, useOperationText } from './text.ts';

/** Whether the command takes parameters (then the button opens the form first). */
export function hasParameters(available: Pick<AvailableCommand, 'parameters'>): boolean {
  return Object.keys(available.parameters.properties ?? {}).length > 0;
}

/** The parameter defaults of the schema (UIO-U-072). */
export function parameterDefaults(available: Pick<AvailableCommand, 'parameters'>): Record<string, unknown> {
  const values: Record<string, unknown> = {};
  for (const [name, property] of Object.entries(available.parameters.properties ?? {})) {
    if ('default' in property) {
      values[name] = property['default'];
    }
  }
  return values;
}

const formTypes = new Set(['string', 'number', 'integer', 'boolean', 'array', 'object']);

export interface CommandFormProps {
  available: Pick<AvailableCommand, 'command' | 'parameters'>;
  values: Record<string, unknown>;
  onChange: (values: Record<string, unknown>) => void;
  fieldErrors?: Record<string, string>;
}

/** The parameters of a command as a `SchemaForm`, with names from the device type bundle (UIO §10.1). */
export function CommandForm({ available, values, onChange, fieldErrors }: CommandFormProps) {
  const { t } = useOperationText();
  const schema = useMemo<JSONSchema>(() => {
    const properties: Record<string, JSONSchemaProperty> = {};
    for (const [name, raw] of Object.entries(available.parameters.properties ?? {})) {
      const type = typeof raw['type'] === 'string' ? raw['type'] : 'string';
      // MOD types the form has no editor for (duration, timestamp, entityRef) are entered as text.
      properties[name] = {
        ...(raw as JSONSchemaProperty),
        type: (formTypes.has(type) ? type : 'string') as NonNullable<JSONSchemaProperty['type']>,
        title: translateOr(t, commandParameterKey(available.command, name), name),
        ...(Array.isArray(raw['enum'])
          ? {
              'x-wp-ui': {
                ...hintsOf(raw),
                enumLabels: Object.fromEntries(
                  raw['enum'].map((value) => [
                    String(value),
                    choiceText(t, available.command, name, raw, String(value)),
                  ]),
                ),
              },
            }
          : {}),
      };
    }
    return {
      type: 'object',
      properties,
      ...(available.parameters.required ? { required: available.parameters.required } : {}),
    };
  }, [available, t]);
  return <SchemaForm schema={schema} values={values} onChange={onChange} {...(fieldErrors ? { fieldErrors } : {})} />;
}
