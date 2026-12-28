import { useCulture, useT } from '@watchpoint/i18n';
import { pick, type Text } from '@watchpoint/operation/synoptics';
import { fieldClass } from '../registry/fields.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { toLayer } from './layers.ts';

/** The layer of what is selected; empty when it is on several. */
export function LayerSelect(props: {
  document: PlanDocument;
  selection: readonly string[];
  readOnly: boolean;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const chosen = new Set(props.selection);
  const on = new Set(props.document.elements.flatMap((e) => (chosen.has(e.id) ? [e.layer] : [])));
  return (
    <label className="flex items-center gap-2">
      <span className="whitespace-nowrap">{t('config.synoptics.layers.of')}</span>
      <select
        className={`${fieldClass} min-w-0 flex-1`}
        disabled={props.readOnly}
        value={on.size === 1 ? [...on][0] : ''}
        onChange={(event) => {
          props.onChange('layer', toLayer(props.selection, event.target.value));
        }}
      >
        {on.size === 1 ? null : <option value="" />}
        {props.document.layers.map((layer) => (
          <option key={layer.id} value={layer.id} disabled={layer.locked === true}>
            {pick(layer.name as Text | undefined, culture) || t('config.synoptics.layers.unnamed')}
          </option>
        ))}
      </select>
    </label>
  );
}
