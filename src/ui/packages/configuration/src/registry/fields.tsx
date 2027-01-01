import { Checkbox, Field as LabelledControl, type FieldProps, LocalizedNameInput, Select } from '@watchpoint/ui';
import { useId, type ReactNode } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import type { LocalizedName } from '../shared/configApi.ts';
import { fieldIdOf } from '../shared/problems.ts';
import { useLocationPaths, useNameText, useTagRecords } from './queries.ts';

export const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** A labelled control; what is wrong with its value stands under it, and the control says it too. */
export function ProblemField({
  messages = [],
  className = 'max-w-2xl',
  ...field
}: Omit<FieldProps, 'error'> & { messages?: readonly string[] | undefined }) {
  return (
    <LabelledControl
      {...field}
      className={className}
      error={
        messages.length === 0 ? undefined : (
          <span data-testid="field-problems">
            {messages.map((message, index) => (
              <span key={index} className="block">
                {message}
              </span>
            ))}
          </span>
        )
      }
    />
  );
}

/** A labelled field of an editor, with its problems under it (UIF §6). */
export function Field(props: { label: string; pointer: string; parts: EditorParts; children(id: string): ReactNode }) {
  const id = fieldIdOf(props.pointer) ?? props.pointer;
  return (
    <ProblemField label={props.label} id={id} messages={props.parts.messagesAt(props.pointer)}>
      {props.children(id)}
    </ProblemField>
  );
}

const set = (parts: EditorParts, key: string, value: unknown) => {
  const next = { ...parts.value };
  if (value === undefined || value === '') {
    Reflect.deleteProperty(next, key);
  } else {
    next[key] = value;
  }
  parts.setValue(next);
};

/** `name` (localized, CFG `@NAME`). */
export function NameField(props: { parts: EditorParts; label: string; optional?: boolean }) {
  const value = props.parts.value['name'] as LocalizedName | undefined;
  return (
    <Field label={props.label} pointer="/name" parts={props.parts}>
      {() => (
        <LocalizedNameInput
          value={value ?? { default: '' }}
          onChange={(next) => {
            set(props.parts, 'name', props.optional === true && next.default === '' ? undefined : next);
          }}
        />
      )}
    </Field>
  );
}

/** A location picker over the location paths ("Campus › Building A › Lobby"). */
export function LocationSelect(props: {
  id?: string;
  value: string | undefined;
  onChange(id: string | undefined): void;
  /** Label of the empty choice; without it a location is required. */
  empty?: string;
  exclude?: (id: string) => boolean;
  label?: string;
}) {
  const paths = useLocationPaths();
  return (
    <Select
      id={props.id}
      aria-label={props.label}
      size="sm"
      value={props.value ?? ''}
      onChange={(event) => {
        props.onChange(event.target.value === '' ? undefined : event.target.value);
      }}
    >
      {props.empty === undefined ? null : <option value="">{props.empty}</option>}
      {[...paths.entries()]
        .filter(([id]) => props.exclude?.(id) !== true)
        .sort((a, b) => a[1].localeCompare(b[1]))
        .map(([id, path]) => (
          <option key={id} value={id}>
            {path}
          </option>
        ))}
    </Select>
  );
}

/** `locationId` / `parentId`. */
export function LocationField(props: {
  parts: EditorParts;
  pointer: '/locationId' | '/parentId';
  label: string;
  empty?: string;
  exclude?: (id: string) => boolean;
}) {
  const key = props.pointer.slice(1);
  return (
    <Field label={props.label} pointer={props.pointer} parts={props.parts}>
      {(id) => (
        <LocationSelect
          id={id}
          value={props.parts.value[key] as string | undefined}
          {...(props.empty === undefined ? {} : { empty: props.empty })}
          {...(props.exclude === undefined ? {} : { exclude: props.exclude })}
          onChange={(value) => {
            set(props.parts, key, value);
          }}
        />
      )}
    </Field>
  );
}

/** `tags`: one checkbox per tag, with its colour. */
export function TagsField(props: { parts: EditorParts; label: string }) {
  const tags = useTagRecords().data ?? [];
  const text = useNameText();
  const groupId = useId();
  const value = (props.parts.value['tags'] as string[] | undefined) ?? [];
  return (
    <fieldset className="flex flex-col gap-1 text-sm" aria-labelledby={groupId}>
      <legend id={groupId} className="font-medium">
        {props.label}
      </legend>
      <div className="flex flex-wrap gap-2">
        {tags.map((tag) => (
          <Checkbox
            key={tag.id}

            checked={value.includes(tag.id)}
            onChange={(event) => {
              set(props.parts, 'tags', event.target.checked ? [...value, tag.id] : value.filter((v) => v !== tag.id));
            }}
          >
            {tag.color === null ? null : (
              <span
                aria-hidden="true"
                className="inline-block size-2 rounded-full"
                style={{ backgroundColor: tag.color }}
              />
            )}
            {text(tag.name)}
          </Checkbox>
        ))}
      </div>
      <FieldProblems messages={props.parts.messagesAt('/tags')} />
    </fieldset>
  );
}

/** A boolean member as a checkbox. */
export function CheckField(props: { parts: EditorParts; name: string; label: string; fallback: boolean }) {
  const id = fieldIdOf(`/${props.name}`) ?? props.name;
  const value = props.parts.value[props.name];
  return (
    <Checkbox
      id={id}

      checked={typeof value === 'boolean' ? value : props.fallback}
      onChange={(event) => {
        set(props.parts, props.name, event.target.checked);
      }}
    >
      {props.label}
    </Checkbox>
  );
}

export { set as setMember };
