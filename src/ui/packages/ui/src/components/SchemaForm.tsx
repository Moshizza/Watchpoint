import { useT } from '@watchpoint/i18n';
import { Lock } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { cn } from '../utils.ts';
import { Button } from './Button.tsx';
import { Checkbox } from './Choice.tsx';
import { Field, PasswordInput, Select, TextInput } from './Field.tsx';

export interface JSONSchemaProperty {
  type?: 'string' | 'number' | 'integer' | 'boolean' | 'array' | 'object';
  title?: string;
  description?: string;
  default?: unknown;
  enum?: (string | number)[];
  minimum?: number;
  maximum?: number;
  'x-wp-ui'?: {
    group?: string;
    /** Validated with the schema but drawn by the editor's own parts (pickers, localized names). */
    custom?: boolean;
    advanced?: boolean;
    secret?: boolean;
    /** Shown texts of `enum` values (the values themselves otherwise). */
    enumLabels?: Record<string, string>;
    visibleWhen?: {
      field: string;
      equals: unknown;
    };
  };
}

export interface JSONSchema {
  type: 'object';
  properties: Record<string, JSONSchemaProperty>;
  required?: string[];
}

/** A field drawn by the caller instead of the form's own input (durations, tables, JSON). */
export interface SchemaFormWidget {
  key: string;
  property: JSONSchemaProperty;
  /** Id the input must carry: the field's label points at it. */
  id: string;
  value: unknown;
  onChange: (value: unknown) => void;
}

export interface SchemaFormProps {
  schema: JSONSchema;
  values: Record<string, unknown>;
  onChange: (values: Record<string, unknown>) => void;
  fieldErrors?: Record<string, string>;
  className?: string;
  /** Draws a field's input; `undefined` leaves it to the form. */
  renderWidget?: (field: SchemaFormWidget) => ReactNode | undefined;
}

export function SchemaForm({ schema, values, onChange, fieldErrors, className, renderWidget }: SchemaFormProps) {
  const t = useT('app');
  const [showAdvanced, setShowAdvanced] = useState(false);
  const [replacedSecrets, setReplacedSecrets] = useState<Set<string>>(new Set());

  const handleFieldChange = (key: string, val: unknown) => {
    onChange({
      ...values,
      [key]: val,
    });
  };

  const isVisible = (prop: JSONSchemaProperty): boolean => {
    const visibleWhen = prop['x-wp-ui']?.visibleWhen;
    if (!visibleWhen) return true;
    return values[visibleWhen.field] === visibleWhen.equals;
  };

  const regularFields: [string, JSONSchemaProperty][] = [];
  const advancedFields: [string, JSONSchemaProperty][] = [];

  for (const [key, prop] of Object.entries(schema.properties)) {
    if (!isVisible(prop)) continue;
    if (prop['x-wp-ui']?.advanced) {
      advancedFields.push([key, prop]);
    } else {
      regularFields.push([key, prop]);
    }
  }

  const renderField = (key: string, prop: JSONSchemaProperty) => {
    const isSecret = prop['x-wp-ui']?.secret;
    const pointer = `/${key}`;
    const altPointer = `/settings/${key}`;
    const errorMsg = fieldErrors?.[pointer] ?? fieldErrors?.[altPointer];
    const isRequired = schema.required?.includes(key);
    const val = values[key] ?? prop.default ?? '';
    const widget = renderWidget?.({
      key,
      property: prop,
      id: `field-${key}`,
      value: values[key] ?? prop.default,
      onChange: (next) => handleFieldChange(key, next),
    });

    const isNumber = prop.type === 'number' || prop.type === 'integer';
    const field = (control: ReactNode) => (
      <div key={key} data-testid={`schema-field-${key}`}>
        <Field
          id={`field-${key}`}
          required={isRequired ?? false}
          hint={prop.description}
          error={errorMsg && <span data-testid={`field-error-${key}`}>{errorMsg}</span>}
          label={
            <span className="inline-flex items-center gap-1.5">
              {prop.title ?? key}
              {isSecret && <Lock className="size-3.5 text-wp-text-muted" aria-hidden="true" />}
            </span>
          }
        >
          {control}
        </Field>
      </div>
    );

    if (widget !== undefined) {
      return field(widget);
    }
    if (isSecret) {
      return field(
        val && !replacedSecrets.has(key) ? (
          <div className="flex items-center gap-3">
            <span className="text-wp-text-muted select-none">{t('form.secretSet')}</span>
            <Button
              size="sm"
              onClick={() => {
                setReplacedSecrets((prev) => new Set(prev).add(key));
                handleFieldChange(key, '');
              }}
            >
              {t('form.secretReplace')}
            </Button>
          </div>
        ) : (
          <PasswordInput value={String(val)} onChange={(e) => handleFieldChange(key, e.target.value)} />
        ),
      );
    }
    if (prop.type === 'boolean') {
      return field(<Checkbox checked={Boolean(val)} onChange={(e) => handleFieldChange(key, e.target.checked)} />);
    }
    if (prop.enum) {
      const options = prop.enum;
      return field(
        <Select
          value={String(val)}
          onChange={(e) =>
            handleFieldChange(
              key,
              options.find((opt) => String(opt) === e.target.value),
            )
          }
        >
          {/* Else the first one would look chosen while nothing is. */}
          {val === '' && !options.includes('') ? <option value="">{t('form.choose')}</option> : null}
          {options.map((opt) => (
            <option key={String(opt)} value={String(opt)}>
              {prop['x-wp-ui']?.enumLabels?.[String(opt)] ?? String(opt)}
            </option>
          ))}
        </Select>,
      );
    }
    return field(
      <TextInput
        type={isNumber ? 'number' : 'text'}
        value={String(val)}
        onChange={(e) => {
          const v = e.target.value;
          handleFieldChange(key, isNumber ? (v === '' ? '' : Number(v)) : v);
        }}
      />,
    );
  };

  return (
    <form
      data-testid="schema-form"
      onSubmit={(e) => e.preventDefault()}
      className={cn('space-y-4 p-4 border border-wp-border rounded bg-wp-surface', className)}
    >
      <div className="space-y-4">{regularFields.map(([key, prop]) => renderField(key, prop))}</div>

      {advancedFields.length > 0 && (
        <div className="pt-3 border-t border-wp-border">
          <Button
            variant="quiet"
            size="sm"
            data-testid="toggle-advanced"
            aria-expanded={showAdvanced}
            onClick={() => setShowAdvanced(!showAdvanced)}
          >
            {t('form.advanced')}
          </Button>
          {showAdvanced && (
            <div data-testid="advanced-fields" className="mt-4 space-y-4 ps-2 border-s border-wp-border">
              {advancedFields.map(([key, prop]) => renderField(key, prop))}
            </div>
          )}
        </div>
      )}
    </form>
  );
}
