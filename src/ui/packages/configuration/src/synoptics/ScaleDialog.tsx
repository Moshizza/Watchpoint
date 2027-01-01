import { useT } from '@watchpoint/i18n';
import { Field, Message, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { AddDialog } from './AddDialog.tsx';
import { tidy } from './commands.ts';
import { numberFrom } from './numbers.ts';
import type { At } from './picking.ts';

/** The limit of the plan format (`schemas/synoptic.schema.json`). */
const largest = 100_000;
const rounded = (value: number) => Number(value.toPrecision(6));

/** The scale of a plan (spec SYN §9.3): two points and how far they are apart, or the metres of one unit. */
export function ScaleDialog(props: {
  points: readonly [At, At];
  /** What the plan has now. */
  metersPerUnit: number | undefined;
  disabled: boolean;
  onApply(metersPerUnit: number): void;
  onClose(): void;
}) {
  const t = useT('app');
  const [from, to] = props.points;
  const [places, setPlaces] = useState({
    x1: String(tidy(from.x)),
    y1: String(tidy(from.y)),
    x2: String(tidy(to.x)),
    y2: String(tidy(to.y)),
  });
  /** The one of the two that was written last; the other one follows from it. */
  const [written, setWritten] = useState<{ readonly what: 'distance' | 'scale'; readonly text: string }>({
    what: 'distance',
    text: '',
  });
  const [x1, y1, x2, y2] = [places.x1, places.y1, places.x2, places.y2].map(numberFrom);
  const units =
    x1 === undefined || y1 === undefined || x2 === undefined || y2 === undefined
      ? undefined
      : Math.hypot(x2 - x1, y2 - y1);
  const known = units !== undefined && units > 0 ? units : undefined;
  const value = numberFrom(written.text);
  const found =
    written.what === 'scale' ? value : value === undefined || known === undefined ? undefined : value / known;
  const scale = found === undefined ? undefined : rounded(found);
  const good = scale !== undefined && scale > 0 && scale <= largest;
  const other = written.text === '' ? '' : undefined;
  const distance =
    written.what === 'distance'
      ? written.text
      : (other ?? (good && known !== undefined ? String(rounded(scale * known)) : ''));
  const perUnit = written.what === 'scale' ? written.text : (other ?? (good ? String(scale) : ''));
  const field = (label: string, text: string, change: (text: string) => void) => (
    <Field label={label} className="flex-1">
      <TextInput
        inputMode="decimal"
        dir="ltr"
        size="sm"
        className="w-full! min-w-0"
        value={text}
        onChange={(event) => {
          change(event.target.value);
        }}
      />
    </Field>
  );
  const place = (which: keyof typeof places) =>
    field(t(`config.synoptics.scale.${which}`), places[which], (text) => {
      setPlaces({ ...places, [which]: text });
    });
  return (
    <AddDialog
      title={t('config.synoptics.scale.title')}
      confirm={t('config.synoptics.apply')}
      ready={good}
      disabled={props.disabled}
      onClose={props.onClose}
      onSubmit={() => {
        if (good) {
          props.onApply(scale);
        }
      }}
    >
      {field(t('config.synoptics.scale.distance'), distance, (text) => {
        setWritten({ what: 'distance', text });
      })}
      <div className="flex gap-3">
        {place('x1')}
        {place('y1')}
      </div>
      <div className="flex gap-3">
        {place('x2')}
        {place('y2')}
      </div>
      {known === undefined && written.what === 'distance' ? (
        <Message tone="error">{t('config.synoptics.scale.onePoint')}</Message>
      ) : null}
      {field(t('config.synoptics.scale.perUnit'), perUnit, (text) => {
        setWritten({ what: 'scale', text });
      })}
      {props.metersPerUnit === undefined ? null : (
        <p>{t('config.synoptics.scale.now', { scale: String(props.metersPerUnit) })}</p>
      )}
      {written.text !== '' && !good ? <Message tone="error">{t('config.synoptics.scale.wrong')}</Message> : null}
    </AddDialog>
  );
}
