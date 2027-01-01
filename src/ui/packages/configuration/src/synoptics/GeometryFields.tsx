import { useT } from '@watchpoint/i18n';
import { num, ownBoundsOf, type DrawItem } from '@watchpoint/operation/synoptics';
import { TextInput } from '@watchpoint/ui';
import { useId, useState } from 'react';
import { isUniform, moveBy, pull, rotateBy, sizingOf } from './commands.ts';
import type { PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { numberFrom } from './numbers.ts';
import { frameOf, onFrame } from './picking.ts';

/** A number that is taken over when it is confirmed with Enter or left; what is no number goes back to what it was. */
export function NumberField(props: {
  label: string;
  value: number;
  disabled: boolean;
  inline?: boolean;
  onChange(value: number): void;
}) {
  const [typed, setTyped] = useState<string | undefined>(undefined);
  const id = useId();
  const take = () => {
    const value = numberFrom(typed ?? '');
    setTyped(undefined);
    if (value !== undefined && value !== props.value) {
      props.onChange(value);
    }
  };
  return (
    <div className={props.inline === true ? 'flex items-center gap-2' : 'flex flex-col gap-1'}>
      <label htmlFor={id} className="whitespace-nowrap">
        {props.label}
      </label>
      <TextInput
        id={id}
        inputMode="decimal"
        dir="ltr"
        size="sm"
        className="w-full! min-w-0"
        disabled={props.disabled}
        value={typed ?? String(props.value)}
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
    </div>
  );
}

const tidy = (value: number) => Math.round(value * 100) / 100;

/** Place, size and turn of the one selected element as numbers: what the handles do, without a pointer. */
export function GeometryFields(props: {
  element: PlanElement;
  /** What is drawn of it; `undefined` of a group. */
  item: DrawItem | undefined;
  readOnly: boolean;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { element, item, readOnly, onChange } = props;
  const own = item === undefined ? undefined : ownBoundsOf(item);
  const [x, y, rotation] = [num(element.x, 0), num(element.y, 0), num(element.rotation, 0)];
  const [width, height] = own === undefined ? [0, 0] : [own.right - own.left, own.bottom - own.top];
  /** A size is pulled at the far side, the way the element is turned. */
  const size = (handle: { x: 0 | 1; y: 0 | 1 }, by: number) => {
    if (item !== undefined) {
      const turn = ((item.placement.rotation + (handle.y === 1 ? 90 : 0)) * Math.PI) / 180;
      const way = by * item.placement.scale;
      onChange('resize', pull(item, handle, way * Math.cos(turn), way * Math.sin(turn)));
    }
  };
  const turn = (to: number) => {
    const frame =
      item === undefined ? undefined : frameOf([{ item, root: item.id, box: ownBoundsOf(item) }], [item.id]);
    const middle = frame === undefined ? { x, y } : onFrame(frame.frame, { x: 0, y: 0 });
    onChange('rotate', rotateBy([element.id], to - rotation, middle));
  };
  return (
    <fieldset className="grid grid-cols-2 gap-2 text-sm" data-testid="geometry">
      <legend className="mb-1 font-semibold">{t('config.synoptics.geometry')}</legend>
      <NumberField
        label={t('config.synoptics.x')}
        value={x}
        disabled={readOnly}
        onChange={(to) => {
          onChange('move', moveBy([element.id], to - x, 0));
        }}
      />
      <NumberField
        label={t('config.synoptics.y')}
        value={y}
        disabled={readOnly}
        onChange={(to) => {
          onChange('move', moveBy([element.id], 0, to - y));
        }}
      />
      {own === undefined ? null : (
        <>
          <NumberField
            label={t('config.synoptics.width')}
            value={tidy(width)}
            disabled={readOnly}
            onChange={(to) => {
              size({ x: 1, y: 0 }, to - width);
            }}
          />
          <NumberField
            label={t('config.synoptics.height')}
            value={tidy(height)}
            disabled={readOnly || isUniform(element) || sizingOf(element) === 'width' || height === 0}
            onChange={(to) => {
              size({ x: 0, y: 1 }, to - height);
            }}
          />
        </>
      )}
      <NumberField label={t('config.synoptics.rotation')} value={rotation} disabled={readOnly} onChange={turn} />
    </fieldset>
  );
}
