import { useT } from '@watchpoint/i18n';
import type { Text } from '@watchpoint/operation/synoptics';
import { Field, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { AddDialog } from './AddDialog.tsx';
import { isWritten, LanguageFields, written } from './LanguageFields.tsx';
import type { LayerSettings } from './layers.ts';
import { numberFrom } from './numbers.ts';

type Settings = Pick<LayerSettings, 'name' | 'minZoom' | 'maxZoom'>;

/** People say a zoom in per cent, the plan has it as a factor. */
const shown = (zoom: number | undefined) => (zoom === undefined ? '' : String(Math.round(zoom * 10_000) / 100));
/** `undefined` without a limit, `null` for what is no zoom. */
function zoomOf(text: string): number | undefined | null {
  if (text.trim() === '') {
    return undefined;
  }
  const value = numberFrom(text);
  return value !== undefined && value >= 0 && value <= 100_000 ? value / 100 : null;
}

/** Name and zoom range of a layer. */
export function LayerDialog(props: {
  title: string;
  initial: Settings;
  disabled: boolean;
  onConfirm(settings: Settings): void;
  onClose(): void;
}) {
  const t = useT('app');
  const { initial } = props;
  const [name, setName] = useState<Text>(initial.name);
  const [zoom, setZoom] = useState({ min: shown(initial.minZoom), max: shown(initial.maxZoom) });
  const [min, max] = [zoomOf(zoom.min), zoomOf(zoom.max)];
  const sensible = min !== null && max !== null && (max === undefined || max > (min ?? 0));
  return (
    <AddDialog
      title={props.title}
      confirm={t('config.synoptics.apply')}
      ready={isWritten(name) && sensible}
      disabled={props.disabled}
      onClose={props.onClose}
      onSubmit={() => {
        if (sensible) {
          props.onConfirm({ name: written(name), minZoom: min, maxZoom: max });
        }
      }}
    >
      <LanguageFields value={name} label={(language) => t(`config.synoptics.nameIn.${language}`)} onChange={setName} />
      <div className="flex gap-3">
        {(['min', 'max'] as const).map((which) => (
          <Field key={which} label={t(`config.synoptics.layers.${which}`)} className="flex-1">
            <TextInput
              size="sm"
              inputMode="decimal"
              dir="ltr"
              value={zoom[which]}
              aria-invalid={!sensible}
              onChange={(event) => {
                setZoom({ ...zoom, [which]: event.target.value });
              }}
            />
          </Field>
        ))}
      </div>
      <p>{t('config.synoptics.layers.zoomHelp')}</p>
    </AddDialog>
  );
}
