import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { canSplit, cornersOn, fewestCorners, moveCorner, removeCorner, splitCorner } from './corners.ts';
import type { PlanElement } from './document.ts';
import { NumberField } from './GeometryFields.tsx';
import type { Command } from './history.ts';

const tidy = (value: number) => Math.round(value * 100) / 100;

/** The corners of a line or an area as numbers on the plan: what their handles do, without a pointer. */
export function CornerFields(props: {
  element: PlanElement;
  readOnly: boolean;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { element, readOnly, onChange } = props;
  const corners = cornersOn(element);
  const [chosen, setChosen] = useState(0);
  const at = Math.min(chosen, corners.length - 1);
  const corner = corners[at];
  if (corner === undefined) {
    return null;
  }
  return (
    <fieldset className="grid grid-cols-2 gap-2 text-sm" data-testid="corners">
      <legend className="mb-1 font-medium">{t('config.synoptics.corners.title', { count: corners.length })}</legend>
      <label className="col-span-2 flex items-center gap-2">
        {t('config.synoptics.corners.corner')}
        <select
          className={fieldClass}
          value={at}
          onChange={(event) => {
            setChosen(Number(event.target.value));
          }}
        >
          {corners.map((_, i) => (
            <option key={i} value={i}>
              {t('config.synoptics.corners.number', { number: i + 1 })}
            </option>
          ))}
        </select>
      </label>
      <NumberField
        label={t('config.synoptics.corners.x')}
        value={tidy(corner.x)}
        disabled={readOnly}
        onChange={(to) => {
          onChange('corner', moveCorner(element.id, at, to - corner.x, 0));
        }}
      />
      <NumberField
        label={t('config.synoptics.corners.y')}
        value={tidy(corner.y)}
        disabled={readOnly}
        onChange={(to) => {
          onChange('corner', moveCorner(element.id, at, 0, to - corner.y));
        }}
      />
      <button
        type="button"
        className={buttonClass}
        disabled={readOnly || !canSplit(element, at)}
        onClick={() => {
          onChange('corner', splitCorner(element.id, at));
          setChosen(at + 1);
        }}
      >
        {t('config.synoptics.corners.add')}
      </button>
      <button
        type="button"
        className={buttonClass}
        disabled={readOnly || corners.length <= fewestCorners(element)}
        onClick={() => {
          onChange('corner', removeCorner(element.id, at));
        }}
      >
        {t('config.synoptics.corners.remove')}
      </button>
    </fieldset>
  );
}
