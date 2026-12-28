import { useT } from '@watchpoint/i18n';
import { num, type Text } from '@watchpoint/operation/synoptics';
import { useEffect, useId, useRef, useState } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import type { PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { LanguageFields, written } from './LanguageFields.tsx';
import { numberFrom } from './numbers.ts';
import { commonFields, hasDialog, setField, shownNumber, valueOf, type Field, type Shared } from './properties.ts';

/** A colour of the plan format, as it is written there. */
const colourOf = (text: string) => (/^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(text.trim()) ? text.trim() : undefined);

interface FieldProps<Kind extends Field['kind']> {
  readonly field: Extract<Field, { kind: Kind }>;
  readonly label: string;
  readonly shared: Shared;
  readonly disabled: boolean;
  onSet(value: unknown): void;
}

/** A line that is taken when it is left or Enter is pressed; what makes no sense is not taken, and what is there stays. */
function Line(props: {
  shown: string;
  mixed: boolean;
  disabled: boolean;
  id: string;
  /** `null`: not this. */
  read(text: string): unknown;
  onSet(value: unknown): void;
}) {
  const t = useT('app');
  const [typed, setTyped] = useState<string>();
  const take = () => {
    setTyped(undefined);
    // Only what was changed: a value that differs between the elements is not made the same by looking at it.
    if (typed !== undefined && typed !== props.shown) {
      const value = typed.trim() === '' ? undefined : props.read(typed);
      if (value !== null) {
        props.onSet(value);
      }
    }
  };
  return (
    <input
      id={props.id}
      dir="ltr"
      className={`${fieldClass} w-full min-w-0`}
      disabled={props.disabled}
      placeholder={props.mixed ? t('config.synoptics.properties.mixed') : ''}
      value={typed ?? props.shown}
      onChange={(event) => {
        setTyped(event.target.value);
      }}
      onBlur={take}
      onKeyDown={(event) => {
        if (event.key === 'Enter') {
          take();
        } else if (event.key === 'Escape') {
          setTyped(undefined);
        }
      }}
    />
  );
}

function NumberLine({ field, label, shared, disabled, onSet }: FieldProps<'number'>) {
  const id = useId();
  const factor = field.percent === true ? 100 : 1;
  return (
    <>
      <label htmlFor={id}>{label}</label>
      <Line
        id={id}
        shown={shared.mixed ? '' : shownNumber(shared.value, field.percent)}
        mixed={shared.mixed}
        disabled={disabled}
        read={(text) => {
          const value = numberFrom(text);
          return value === undefined || value / factor < field.min || value / factor > field.max
            ? null
            : value / factor;
        }}
        onSet={onSet}
      />
    </>
  );
}

function ColourLine({ label, shared, disabled, onSet }: FieldProps<'colour'>) {
  const id = useId();
  const t = useT('app');
  const value = shared.mixed || typeof shared.value !== 'string' ? '' : shared.value;
  return (
    <>
      <label htmlFor={id}>{label}</label>
      <div className="flex gap-1">
        <Line
          id={id}
          shown={value}
          mixed={shared.mixed}
          disabled={disabled}
          read={(text) => colourOf(text) ?? null}
          onSet={onSet}
        />
        <input
          type="color"
          className="h-8 w-8 shrink-0"
          aria-label={t('config.synoptics.properties.choose', { name: label })}
          disabled={disabled}
          value={value === '' ? '#808080' : value.slice(0, 7).toLowerCase()}
          onChange={(event) => {
            onSet(event.target.value);
          }}
        />
      </div>
    </>
  );
}

function ChoiceLine({ field, label, shared, disabled, onSet }: FieldProps<'choice'>) {
  const id = useId();
  const t = useT('app');
  return (
    <>
      <label htmlFor={id}>{label}</label>
      <select
        id={id}
        className={`${fieldClass} w-full min-w-0`}
        disabled={disabled}
        value={shared.mixed ? '' : String(shared.value)}
        onChange={(event) => {
          onSet(event.target.value);
        }}
      >
        {shared.mixed ? (
          <option value="" disabled>
            {t('config.synoptics.properties.mixed')}
          </option>
        ) : null}
        {field.choices.map((choice) => (
          <option key={choice} value={choice}>
            {t(`config.synoptics.properties.${field.key}Is.${choice}`)}
          </option>
        ))}
      </select>
    </>
  );
}

function CheckLine({ label, shared, disabled, onSet }: FieldProps<'check'>) {
  const box = useRef<HTMLInputElement>(null);
  useEffect(() => {
    if (box.current !== null) {
      box.current.indeterminate = shared.mixed;
    }
  }, [shared.mixed]);
  return (
    <label className="col-span-2 flex items-center gap-2">
      <input
        ref={box}
        type="checkbox"
        disabled={disabled}
        checked={!shared.mixed && shared.value === true}
        onChange={(event) => {
          onSet(event.target.checked);
        }}
      />
      {label}
    </label>
  );
}

function LocationLine({ label, shared, disabled, onSet }: FieldProps<'location'>) {
  const t = useT('app');
  return (
    <fieldset disabled={disabled} className="contents">
      <span aria-hidden>{label}</span>
      <LocationSelect
        label={label}
        value={shared.mixed || typeof shared.value !== 'string' ? undefined : shared.value}
        onChange={onSet}
        empty={t(`config.synoptics.${shared.mixed ? 'properties.mixed' : 'noLocation'}`)}
      />
    </fieldset>
  );
}

/** What an element is called: every language together, taken when the fields are left. */
function WordsLine({ shared, disabled, onSet }: FieldProps<'words'>) {
  const t = useT('app');
  const [typed, setTyped] = useState<Text>();
  const value = shared.mixed ? {} : ((shared.value as Text | undefined) ?? {});
  return (
    <fieldset disabled={disabled} className="col-span-2 flex flex-col gap-1">
      <LanguageFields
        value={typed ?? value}
        label={(language) => t(`config.synoptics.nameIn.${language}`)}
        onChange={setTyped}
        onLeave={() => {
          if (typed !== undefined) {
            const text = written(typed);
            setTyped(undefined);
            onSet(Object.keys(text).length === 0 ? undefined : text);
          }
        }}
      />
    </fieldset>
  );
}

function One(props: FieldProps<Field['kind']>) {
  const { field } = props;
  switch (field.kind) {
    case 'number':
      return <NumberLine {...props} field={field} />;
    case 'colour':
      return <ColourLine {...props} field={field} />;
    case 'choice':
      return <ChoiceLine {...props} field={field} />;
    case 'check':
      return <CheckLine {...props} field={field} />;
    case 'location':
      return <LocationLine {...props} field={field} />;
    case 'words':
      return <WordsLine {...props} field={field} />;
  }
}

/** The properties that all selected elements have; one that is set is set for all of them. */
export function PropertyFields(props: {
  elements: readonly PlanElement[];
  readOnly: boolean;
  onChange(label: string, command: Command, options?: { readonly merge?: string }): void;
  /** Opens the dialog in which the element was made. */
  onEdit(element: PlanElement): void;
}) {
  const t = useT('app');
  const { elements, readOnly, onChange } = props;
  const [first, ...others] = elements;
  if (first === undefined) {
    return null;
  }
  const ids = elements.map((e) => e.id);
  /** A zoom range that holds no zoom would hide the element for good. */
  const sensible = (field: Field, value: unknown) =>
    (field.key !== 'minZoom' && field.key !== 'maxZoom') ||
    elements.every((e) => {
      const [min, max] = field.key === 'minZoom' ? [value, e.maxZoom] : [e.minZoom, value];
      return num(min, 0) < num(max, Infinity);
    });
  return (
    <fieldset className="grid grid-cols-[auto_minmax(0,1fr)] items-center gap-2 text-sm" data-testid="properties">
      <legend className="mb-1 font-medium">{t('config.synoptics.properties.title')}</legend>
      {others.length === 0 && hasDialog(first) ? (
        <button
          type="button"
          className={`${buttonClass} col-span-2 justify-self-start`}
          disabled={readOnly}
          onClick={() => {
            props.onEdit(first);
          }}
        >
          {t('config.synoptics.properties.change')}
        </button>
      ) : null}
      {commonFields(elements).map((field) => (
        <One
          key={`${field.key} ${ids.join()}`}
          field={field}
          label={t(`config.synoptics.properties.${field.key}`)}
          shared={valueOf(elements, field)}
          disabled={readOnly}
          onSet={(value) => {
            if (sensible(field, value)) {
              // Choosing a colour tells every colour on the way, and a name is written language by language: one step.
              const merge =
                field.kind === 'colour' || field.kind === 'words' ? { merge: `${field.key} ${ids.join()}` } : undefined;
              onChange('property', setField(ids, field, value), merge);
            }
          }}
        />
      ))}
    </fieldset>
  );
}
