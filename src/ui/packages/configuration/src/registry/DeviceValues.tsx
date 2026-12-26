import { useT } from '@watchpoint/i18n';
import { useId, type ReactNode } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldIdOf } from '../shared/problems.ts';
import { fieldClass } from './fields.tsx';
import { useCustomFields, useNameText, type CustomFieldTarget } from './queries.ts';
import type { Coordinates, CustomFieldRecord, DeviceGeometry, RegistryValue } from './registryApi.ts';
import { geometryDocument } from './registryTypes.ts';
import {
  coordinateMembers,
  geometryMembers,
  geometryProblems,
  geometryTexts,
  inputText,
  isWpValue,
  parseCustomField,
  parseValue,
  type AttributeField,
  type GeometryMember,
} from './values.ts';

const valueText = (value: RegistryValue): string =>
  isWpValue(value)
    ? inputText(value)
    : value === null
      ? ''
      : typeof value === 'object'
        ? JSON.stringify(value)
        : String(value);

/** The browser's calendar button is black unless it knows that the page is dark. */
const darkPicker = 'in-data-[theme=dark]:[color-scheme:dark] in-data-[theme=high-contrast]:[color-scheme:dark]';

/** Texts typed in attribute inputs that do not parse yet, by attribute key (save waits for them). */
export type PendingTexts = Readonly<Record<string, string>>;

/** One typed input: checkbox, choice list or text, with its problems under it. */
function TypedInput(props: {
  label: string;
  input: AttributeField['input'];
  options?: readonly (string | { value: string; label: string })[] | undefined;
  /** Id of the input, when a problem must be able to focus it. */
  id?: string | undefined;
  required?: boolean;
  text: string;
  checked: boolean;
  disabled?: boolean;
  messages: readonly string[];
  testId?: string;
  onText?(text: string): void;
  onChecked?(checked: boolean): void;
}) {
  const ownId = useId();
  const id = props.id ?? ownId;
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
          type={props.input === 'date' ? 'date' : 'text'}
          className={`${fieldClass}${props.input === 'date' ? ` ${darkPicker}` : ''}`}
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
          {props.options.map((option) => {
            const choice = typeof option === 'string' ? { value: option, label: option } : option;
            return (
              <option key={choice.value} value={choice.value}>
                {choice.label}
              </option>
            );
          })}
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

/** A copy of `map` with `key` set, or without it (`undefined`). */
function withKey<T>(map: Readonly<Record<string, T>>, key: string, value: T | undefined): Record<string, T> {
  const next = { ...map };
  if (value === undefined) {
    Reflect.deleteProperty(next, key);
  } else {
    next[key] = value;
  }
  return next;
}

/**
 * The custom fields of a device or location (UIF-U-054): one input per field the site defines, written to the document's `customFields`;
 * texts that do not parse stay pending and keep save disabled. A required field without a value says so; the server asks for
 * it when the custom fields change.
 */
export function CustomFieldsForm(props: {
  parts: EditorParts;
  target: CustomFieldTarget;
  /** The values of the live object. */
  live: Record<string, RegistryValue> | undefined;
  pending: PendingTexts;
  onPending(next: PendingTexts): void;
}) {
  const t = useT('app');
  const text = useNameText();
  const fields = useCustomFields(props.target).data ?? [];
  // A document from before custom fields were part of it leaves the live values as they are: they are shown.
  const values = (props.parts.value['customFields'] ?? props.live ?? {}) as Record<string, RegistryValue>;
  const choices = (field: CustomFieldRecord, current: string) => {
    if (field.kind === 'bool') {
      return [
        { value: 'true', label: t('config.registry.device.yes') },
        { value: 'false', label: t('config.registry.device.no') },
      ];
    }
    // A value that is no longer offered is still shown.
    return field.kind !== 'enum' ? undefined : [...new Set([...field.options, ...(current === '' ? [] : [current])])];
  };
  return (
    <section
      aria-label={t('config.registry.device.customFields')}
      data-testid="custom-fields"
      className="flex flex-col gap-2"
    >
      <h2 className="font-medium">{t('config.registry.device.customFields')}</h2>
      <FieldProblems messages={props.parts.messagesAt('/customFields')} />
      {fields.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.registry.device.noValues')}</p>
      ) : null}
      {fields.map((field) => {
        const pending = props.pending[field.key];
        const current = inputText(values[field.key]);
        const problem = pending === undefined ? undefined : parseCustomField(field, pending);
        const own =
          problem !== undefined && !problem.ok
            ? [t(problem.key, problem.args)]
            : field.required && current === ''
              ? [t('config.validation.required')]
              : [];
        return (
          <TypedInput
            key={field.id}
            id={fieldIdOf(`/customFields/${field.key}`)}
            testId={`custom-field-${field.key}`}
            label={text(field.label)}
            input={
              field.kind === 'date' ? 'date' : field.kind === 'int' || field.kind === 'decimal' ? 'number' : 'string'
            }
            options={choices(field, current)}
            text={pending ?? current}
            checked={false}
            disabled={props.parts.readOnly}
            messages={own.length > 0 ? own : props.parts.messagesAt(`/customFields/${field.key}`)}
            onText={(typed) => {
              const parsed = parseCustomField(field, typed);
              props.onPending(withKey(props.pending, field.key, parsed.ok ? undefined : typed));
              if (parsed.ok) {
                props.parts.setValue({
                  ...props.parts.value,
                  customFields: withKey<unknown>(values, field.key, parsed.value),
                });
              }
            }}
          />
        );
      })}
    </section>
  );
}

/**
 * Where a device is and what it looks at (UIF-U-055), or where a place is (UIF-U-183), written to the document's `member`: a number in its bounds or empty,
 * latitude and longitude both or neither. The texts with a problem stay pending and keep save disabled.
 */
export function GeometryForm(props: {
  parts: EditorParts;
  live: DeviceGeometry | Coordinates | null | undefined;
  /** The member of the document: where a site or location is has only the first two of a device's. */
  member?: 'geometry' | 'coordinates';
  pending: PendingTexts;
  onPending(next: PendingTexts): void;
  children?: ReactNode;
}) {
  const t = useT('app');
  const member = props.member ?? 'geometry';
  const members = member === 'geometry' ? geometryMembers : coordinateMembers;
  const title = t(`config.registry.device.${member}`);
  const geometry = (props.parts.value[member] ?? geometryDocument(props.live)) as Record<string, number>;
  const texts = { ...geometryTexts(geometry), ...props.pending } as Record<GeometryMember, string>;
  const problems = geometryProblems(texts);
  const write = (changed: GeometryMember, typed: string) => {
    const next = { ...texts, [changed]: typed };
    const wrong = geometryProblems(next);
    // The other coordinate is pending too while it is missing, else save would send half a position.
    props.onPending(Object.fromEntries(members.filter((m) => wrong[m] !== undefined).map((m) => [m, next[m]])));
    props.parts.setValue({
      ...props.parts.value,
      [member]: Object.fromEntries(
        members.filter((m) => wrong[m] === undefined && next[m].trim() !== '').map((m) => [m, Number(next[m])]),
      ),
    });
  };
  return (
    <section aria-label={title} data-testid={member} className="flex flex-col gap-2">
      <h2 className="font-medium">{title}</h2>
      {members.map((part) => {
        const problem = problems[part];
        return (
          <TypedInput
            key={part}
            id={fieldIdOf(`/${member}/${part}`)}
            testId={`${member}-${part}`}
            label={t(`config.registry.device.${part}`)}
            input="number"
            text={texts[part]}
            checked={false}
            disabled={props.parts.readOnly}
            messages={
              problem === undefined ? props.parts.messagesAt(`/${member}/${part}`) : [t(problem.key, problem.args)]
            }
            onText={(typed) => {
              write(part, typed);
            }}
          />
        );
      })}
      {props.children}
    </section>
  );
}
