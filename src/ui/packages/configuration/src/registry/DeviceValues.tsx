import { useT } from '@watchpoint/i18n';
import { useId } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from './fields.tsx';
import type { RegistryValue } from './registryApi.ts';
import {
  geometryProblems,
  inputOf,
  inputText,
  isWpValue,
  parseValue,
  pointOf,
  type AttributeField,
  type GeoPoint,
} from './values.ts';

const valueText = (value: RegistryValue): string =>
  isWpValue(value)
    ? inputText(value)
    : value === null
      ? ''
      : typeof value === 'object'
        ? JSON.stringify(value)
        : String(value);

/** Texts typed in attribute inputs that do not parse yet, by attribute key (save waits for them). */
export type PendingTexts = Readonly<Record<string, string>>;

/** One typed input: checkbox, choice list or text, with its problems under it. */
function TypedInput(props: {
  label: string;
  input: AttributeField['input'];
  options?: readonly string[] | undefined;
  required?: boolean;
  text: string;
  checked: boolean;
  disabled?: boolean;
  messages: readonly string[];
  testId?: string;
  onText?(text: string): void;
  onChecked?(checked: boolean): void;
}) {
  const id = useId();
  const problems = `${id}-problems`;
  const described = props.messages.length === 0 ? {} : { 'aria-describedby': problems, 'aria-invalid': true };
  if (props.input === 'boolean') {
    return (
      <div className="flex flex-col gap-1 text-sm" data-testid={props.testId}>
        <label className="flex items-center gap-2">
          <input
            type="checkbox"
            checked={props.checked}
            disabled={props.disabled}
            onChange={(event) => props.onChecked?.(event.target.checked)}
            {...described}
          />
          {props.label}
        </label>
        <FieldProblems messages={props.messages} id={problems} />
      </div>
    );
  }
  return (
    <div className="flex flex-col gap-1 text-sm" data-testid={props.testId}>
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      {props.options === undefined ? (
        <input
          id={id}
          className={fieldClass}
          inputMode={props.input === 'integer' || props.input === 'number' ? 'decimal' : undefined}
          value={props.text}
          disabled={props.disabled}
          onChange={(event) => props.onText?.(event.target.value)}
          {...described}
        />
      ) : (
        <select
          id={id}
          className={fieldClass}
          value={props.text}
          disabled={props.disabled}
          onChange={(event) => props.onText?.(event.target.value)}
          {...described}
        >
          {props.required === true ? null : <option value="" />}
          {props.options.map((option) => (
            <option key={option} value={option}>
              {option}
            </option>
          ))}
        </select>
      )}
      <FieldProblems messages={props.messages} id={problems} />
    </div>
  );
}

/**
 * The attribute form of a device (UIF-U-053): one typed input per field of the type's attribute schema (or per
 * existing value when the type cannot be read), written to the document's `attributes` as full-form values; texts
 * that do not parse stay pending (with their problem) and keep save disabled. Other attributes are listed read-only.
 */
export function AttributesForm(props: {
  parts: EditorParts;
  fields: readonly AttributeField[];
  pending: PendingTexts;
  onPending(next: PendingTexts): void;
}) {
  const t = useT('app');
  const attributes = (props.parts.value['attributes'] ?? {}) as Record<string, RegistryValue>;
  const shown = new Set(props.fields.map((field) => field.key));
  const others = Object.entries(attributes).filter(([key]) => !shown.has(key));
  const write = (key: string, value: unknown) => {
    const next = { ...attributes };
    if (value === undefined) {
      Reflect.deleteProperty(next, key);
    } else {
      next[key] = value as RegistryValue;
    }
    props.parts.setValue({ ...props.parts.value, attributes: next });
  };
  const keep = (key: string, text: string | undefined) => {
    const next = { ...props.pending };
    if (text === undefined) {
      Reflect.deleteProperty(next, key);
    } else {
      next[key] = text;
    }
    props.onPending(next);
  };
  return (
    <section
      aria-label={t('config.registry.device.attributes')}
      data-testid="attributes"
      className="flex flex-col gap-2"
    >
      <h2 className="font-medium">{t('config.registry.device.attributes')}</h2>
      <FieldProblems messages={props.parts.messagesAt('/attributes')} />
      {props.fields.length === 0 && others.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.registry.device.noValues')}</p>
      ) : null}
      {props.fields.map((field) => {
        const pending = props.pending[field.key];
        const problem = pending === undefined ? undefined : parseValue(field, pending);
        const current = attributes[field.key];
        return (
          <TypedInput
            key={field.key}
            testId={`attribute-${field.key}`}
            label={field.key}
            input={field.input}
            options={field.options}
            required={field.required}
            text={pending ?? inputText(current)}
            checked={isWpValue(current) && current.v === true}
            disabled={props.parts.readOnly}
            messages={problem === undefined || problem.ok ? [] : [t(problem.key, problem.args)]}
            onText={(text) => {
              const parsed = parseValue(field, text);
              if (parsed.ok) {
                write(field.key, parsed.value);
                keep(field.key, undefined);
              } else {
                keep(field.key, text);
              }
            }}
            onChecked={(checked) => {
              const parsed = parseValue(field, checked);
              if (parsed.ok) {
                write(field.key, parsed.value);
              }
            }}
          />
        );
      })}
      {others.length === 0 ? null : (
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 text-sm" data-testid="other-attributes">
          {others.map(([key, value]) => (
            <div key={key} className="contents">
              <dt className="text-wp-text-muted">{key}</dt>
              <dd>{valueText(value)}</dd>
            </div>
          ))}
        </dl>
      )}
    </section>
  );
}

/**
 * The custom field values of a device as typed inputs (UIF-U-054): checkbox, number or text by value kind. Read-only:
 * the `registry.device` document does not carry custom fields yet (CFG §4).
 */
export function CustomFieldsView(props: { values: Record<string, RegistryValue> }) {
  const t = useT('app');
  const entries = Object.entries(props.values);
  return (
    <section
      aria-label={t('config.registry.device.customFields')}
      data-testid="custom-fields"
      className="flex flex-col gap-2"
    >
      <h2 className="font-medium">{t('config.registry.device.customFields')}</h2>
      {entries.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.registry.device.noValues')}</p>
      ) : (
        <>
          <p className="text-xs text-wp-text-muted">{t('config.registry.device.notInDocument')}</p>
          {entries.map(([key, value]) => (
            <TypedInput
              key={key}
              testId={`custom-field-${key}`}
              label={key}
              input={inputOf(value) ?? 'string'}
              text={valueText(value)}
              checked={isWpValue(value) && value.v === true}
              disabled
              messages={[]}
            />
          ))}
        </>
      )}
    </section>
  );
}

/**
 * The device's position (UIF-U-055): latitude and longitude of its point, checked (numbers, ranges, both or neither).
 * Read-only: the `registry.device` document does not carry the geometry yet (CFG §4).
 */
export function GeometryView(props: { geometry: { type: string; coordinates: number[] } | null }) {
  const t = useT('app');
  const point = pointOf(props.geometry);
  const problems = geometryProblems(point);
  const names: (keyof GeoPoint)[] = ['latitude', 'longitude'];
  return (
    <section aria-label={t('config.registry.device.geometry')} data-testid="geometry" className="flex flex-col gap-2">
      <h2 className="font-medium">{t('config.registry.device.geometry')}</h2>
      <p className="text-xs text-wp-text-muted">{t('config.registry.device.notInDocument')}</p>
      {names.map((name) => {
        const problem = problems[name];
        return (
          <TypedInput
            key={name}
            testId={`geometry-${name}`}
            label={t(`config.registry.device.${name}`)}
            input="number"
            text={point[name]}
            checked={false}
            disabled
            messages={problem === undefined ? [] : [t(problem.key, problem.args)]}
          />
        );
      })}
    </section>
  );
}
