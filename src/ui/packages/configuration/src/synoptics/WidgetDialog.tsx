import { useT } from '@watchpoint/i18n';
import { str, type Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass, LocationSelect } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { AddressField, useAddresses } from './AddressField.tsx';
import { DeviceField } from './DeviceField.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import { linesOf, SeriesFields, type Line } from './SeriesFields.tsx';

const kinds = ['clock', 'alarmList', 'eventList', 'stateCounters', 'text', 'webPage', 'chart', 'videoTile'] as const;
type Kind = (typeof kinds)[number];

/** Asks which widget a new one is, and for what that one cannot be without. */
export function WidgetDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const before = element as Readonly<Record<string, unknown>>;
  const [kind, setKind] = useState<Kind>(() => kinds.find((one) => one === before['widget']) ?? 'clock');
  const filter = before['filter'] as
    { readonly locations?: readonly string[]; readonly devices?: readonly string[] } | undefined;
  /** The filter as it is, until another place is chosen: it may have more than one place, and devices. */
  const [kept, setKept] = useState(filter);
  const [location, setLocation] = useState(str(before['location']) ?? filter?.locations?.[0]);
  const [text, setText] = useState<Text>((element.text as Text | undefined) ?? {});
  const [address, setAddress] = useState(str(before['url']) ?? '');
  const mayBeShown = useAddresses('page');
  const [camera, setCamera] = useState(str(element.device));
  const [series, setSeries] = useState<readonly Line[]>(() => linesOf(before['series']));
  const url = address.trim();
  /** What it holds; `undefined` while something is missing. */
  const needs = (): object | undefined => {
    switch (kind) {
      case 'clock':
        return {};
      case 'alarmList':
      case 'eventList':
        return kept !== undefined
          ? { filter: kept }
          : { filter: location === undefined ? undefined : { locations: [location] } };
      case 'stateCounters':
        return location === undefined ? undefined : { location };
      case 'text':
        return isWritten(text) ? { text: written(text) } : undefined;
      case 'chart':
        return series.length > 0 ? { series } : undefined;
      case 'videoTile':
        return camera === undefined ? undefined : { device: camera };
      case 'webPage':
        return mayBeShown(url) === true ? { url } : undefined;
    }
  };
  const held = needs();
  const lists = kind === 'alarmList' || kind === 'eventList';
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newWidget')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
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
            onChange={(id) => {
              setLocation(id);
              setKept(undefined);
            }}
            empty={t(`config.synoptics.draw.${lists ? 'everywhere' : 'choose'}`)}
          />
        </label>
      ) : null}
      {lists && (kept?.locations?.length ?? 0) + (kept?.devices?.length ?? 0) > 1 ? (
        <p>{t('config.synoptics.draw.keptFilter')}</p>
      ) : null}
      {kind === 'text' ? (
        <LanguageFields
          value={text}
          label={(language) => t(`config.synoptics.draw.textIn.${language}`)}
          long
          onChange={setText}
        />
      ) : null}
      {kind === 'chart' ? <SeriesFields series={series} onChange={setSeries} /> : null}
      {kind === 'videoTile' ? <DeviceField camera value={camera} onChange={setCamera} /> : null}
      {kind === 'webPage' ? <AddressField value={address} allowed={mayBeShown(url)} onChange={setAddress} /> : null}
    </AddDialog>
  );
}
