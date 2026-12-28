import { useT } from '@watchpoint/i18n';
import { CommandForm, parameterDefaults, useOperationText } from '@watchpoint/operation';
import { isRecord, str, type Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { DeviceField } from './DeviceField.tsx';
import type { NewElement } from './drawing.ts';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import { useBoundDevice } from './useBoundDevice.ts';

type Values = Record<string, unknown>;
/** What a form holds, or nothing when it is empty. */
export const filled = (values: Values): Values | undefined => {
  const given = Object.entries(values).filter(([, value]) => value !== '' && value !== undefined && value !== null);
  return given.length === 0 ? undefined : Object.fromEntries(given);
};
export const textOrNone = (text: Text) => (isWritten(text) ? written(text) : undefined);

/** Asks which command of which device a button sends, with what, and what is said before. */
export function CommandDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const { commandName } = useOperationText();
  const before = element as Readonly<Record<string, unknown>>;
  const [device, setDevice] = useState(str(element.device));
  const [chosen, setChosen] = useState(str(before['command']) ?? '');
  const [values, setValues] = useState<Values>(() =>
    isRecord(before['arguments']) ? { ...(before['arguments'] as Values) } : {},
  );
  const [text, setText] = useState<Text>((element.text as Text | undefined) ?? {});
  const [confirm, setConfirm] = useState<Text>((before['confirm'] as Text | undefined) ?? {});
  const { commands, ready, error } = useBoundDevice(device);
  /** A button for a group stays one until a device is chosen: groups are not made here. */
  const isGroup = before['group'] !== undefined && device === undefined;
  const command = isGroup || Object.hasOwn(commands, chosen) ? chosen : '';
  const definition = isGroup ? undefined : commands[command];
  const given = filled(values);
  const missing = (definition?.parameters.required ?? []).some((name) => given?.[name] === undefined);
  const submit = () => {
    const target = isGroup ? {} : { device, group: undefined, command, arguments: given };
    onAdd({ ...element, ...target, text: textOrNone(text), confirm: textOrNone(confirm) } as NewElement);
  };
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newCommand')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={isGroup || (device !== undefined && definition !== undefined && !missing)}
      disabled={disabled}
      onClose={onClose}
      onSubmit={submit}
    >
      <p>{t('config.synoptics.draw.rights')}</p>
      {isGroup ? <p>{t('config.synoptics.draw.keptGroup')}</p> : null}
      <DeviceField value={device} onChange={setDevice} />
      {isGroup ? null : (
        <label className="flex flex-col gap-1">
          {t('config.synoptics.draw.command')}
          <select
            className={fieldClass}
            value={command}
            disabled={device === undefined || !ready}
            onChange={(event) => {
              const next = commands[event.target.value];
              setChosen(event.target.value);
              setValues(next === undefined ? {} : parameterDefaults(next));
            }}
          >
            <option value="">{t('config.synoptics.draw.choose')}</option>
            {Object.keys(commands).map((path) => (
              <option key={path} value={path}>
                {commandName(path)}
              </option>
            ))}
          </select>
        </label>
      )}
      {error === undefined ? null : <p role="alert">{t('config.synoptics.draw.typeNotRead')}</p>}
      {device !== undefined && ready && Object.keys(commands).length === 0 ? (
        <p role="status">{t('config.synoptics.draw.noCommand')}</p>
      ) : null}
      {Object.keys(definition?.parameters.properties ?? {}).length === 0 ? null : (
        <p>{t('config.synoptics.draw.emptyAsked')}</p>
      )}
      {definition === undefined ? null : (
        <CommandForm
          key={command}
          available={{ command, parameters: definition.parameters }}
          values={values}
          onChange={setValues}
        />
      )}
      <LanguageFields
        value={text}
        label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
        onChange={setText}
      />
      <LanguageFields
        value={confirm}
        label={(language) => t(`config.synoptics.draw.confirmIn.${language}`)}
        onChange={setConfirm}
      />
    </AddDialog>
  );
}
