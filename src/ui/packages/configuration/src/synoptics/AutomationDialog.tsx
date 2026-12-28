import { useCulture, useT } from '@watchpoint/i18n';
import { isRecord, str, type Text } from '@watchpoint/operation/synoptics';
import { SchemaForm, type JSONSchemaProperty } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
import { useManualAutomations } from '../alarms/queries.ts';
import { fieldClass } from '../registry/fields.tsx';
import { nameText } from '../shared/configApi.ts';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { filled, textOrNone } from './CommandDialog.tsx';
import type { NewElement } from './drawing.ts';
import { LanguageFields } from './LanguageFields.tsx';

/** The types of the parameters of an automation (AUT §4) as those of a form. */
const formTypes: Readonly<Record<string, NonNullable<JSONSchemaProperty['type']>>> = {
  bool: 'boolean',
  int: 'integer',
  decimal: 'number',
};

/** Asks which automation a button starts, and with what. */
export function AutomationDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const { culture } = useCulture();
  const before = element as Readonly<Record<string, unknown>>;
  const [automation, setAutomation] = useState(str(before['automation']) ?? '');
  const [values, setValues] = useState<Record<string, unknown>>(() =>
    isRecord(before['parameters']) ? { ...(before['parameters'] as Record<string, unknown>) } : {},
  );
  const [text, setText] = useState<Text>((element.text as Text | undefined) ?? {});
  const known = useManualAutomations();
  const offered = (known.data ?? [])
    .map((a) => ({ ...a, title: nameText(a.name, culture) }))
    .sort((a, b) => a.title.localeCompare(b.title, culture));
  const found = known.data?.find((a) => a.id === automation);
  const unseen = automation !== '' && found === undefined && !known.isLoading;
  const schema = useMemo(
    () => ({
      type: 'object' as const,
      properties: Object.fromEntries(
        (found?.parameters ?? []).map((p) => [p.name, { type: formTypes[p.type] ?? 'string', title: p.name }]),
      ),
      required: (found?.parameters ?? []).flatMap((p) => (p.required ? [p.name] : [])),
    }),
    [found],
  );
  const given = filled(values);
  const missing = schema.required.some((name) => given?.[name] === undefined);
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newAutomation')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={automation !== '' && !missing}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, automation, parameters: given, text: textOrNone(text) } as NewElement);
      }}
    >
      <p>{t('config.synoptics.draw.rights')}</p>
      {unseen ? <p>{t('config.synoptics.draw.keptAutomation')}</p> : null}
      <label className="flex flex-col gap-1">
        {t('config.synoptics.draw.automation')}
        <select
          className={fieldClass}
          value={found === undefined ? '' : automation}
          onChange={(event) => {
            // What the other one was given does not fit this one.
            setValues({});
            setAutomation(event.target.value);
          }}
        >
          <option value="">{t('config.synoptics.draw.choose')}</option>
          {offered.map((a) => (
            <option key={a.id} value={a.id}>
              {a.title}
            </option>
          ))}
        </select>
      </label>
      {Object.keys(schema.properties).length === 0 ? null : (
        <SchemaForm key={automation} schema={schema} values={values} onChange={setValues} />
      )}
      <LanguageFields
        value={text}
        label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
        onChange={setText}
      />
    </AddDialog>
  );
}
