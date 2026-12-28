import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { AddressField, useAddresses } from './AddressField.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';

/** Chart and video tile are not here: they need devices, which come from the panel of devices. */
const kinds = ['clock', 'alarmList', 'eventList', 'stateCounters', 'text', 'webPage'] as const;
type Kind = (typeof kinds)[number];

/** Asks which widget a new one is, and for what that one cannot be without. */
export function WidgetDialog({ element, disabled, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const [kind, setKind] = useState<Kind>('clock');
  const [location, setLocation] = useState<string>();
  const [text, setText] = useState<Text>({});
  const [address, setAddress] = useState('');
  const mayBeShown = useAddresses('page');
  const url = address.trim();
  /** What it holds; `undefined` while something is missing. */
  const needs = (): object | undefined => {
    switch (kind) {
      case 'clock':
        return {};
      case 'alarmList':
      case 'eventList':
        return location === undefined ? {} : { filter: { locations: [location] } };
      case 'stateCounters':
        return location === undefined ? undefined : { location };
      case 'text':
        return isWritten(text) ? { text: written(text) } : undefined;
      case 'webPage':
        return mayBeShown(url) === true ? { url } : undefined;
    }
  };
  const held = needs();
  const lists = kind === 'alarmList' || kind === 'eventList';
  return (
    <AddDialog
      title={t('config.synoptics.draw.newWidget')}
      ready={held !== undefined}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        onAdd({ ...element, widget: kind, ...held });
      }}
    >
      <label className="flex flex-col gap-1">
        {t('config.synoptics.draw.kind')}
        <select
          className={fieldClass}
          value={kind}
          onChange={(event) => {
            setKind(event.target.value as Kind);
          }}
        >
          {kinds.map((one) => (
            <option key={one} value={one}>
              {t(`config.synoptics.draw.widget.${one}`)}
            </option>
          ))}
        </select>
      </label>
      {lists || kind === 'stateCounters' ? (
        <label className="flex flex-col gap-1">
          {t('config.synoptics.location')}
          <LocationSelect
            value={location}
            onChange={setLocation}
            empty={t(`config.synoptics.draw.${lists ? 'everywhere' : 'choose'}`)}
          />
        </label>
      ) : null}
      {kind === 'text' ? (
        <LanguageFields
          value={text}
          label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
          long
          onChange={setText}
        />
      ) : null}
      {kind === 'webPage' ? <AddressField value={address} allowed={mayBeShown(url)} onChange={setAddress} /> : null}
    </AddDialog>
  );
}
