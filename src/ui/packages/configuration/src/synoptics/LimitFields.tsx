import { useT } from '@watchpoint/i18n';
import { isRecord, num, str } from '@watchpoint/operation/synoptics';
import { Button, ColorInput, IconButton } from '@watchpoint/ui';
import { Plus, Trash2 } from 'lucide-react';
import type { PlanElement } from './document.ts';
import { NumberField } from './GeometryFields.tsx';
import type { Command } from './history.ts';
import { setField } from './properties.ts';

const key = 'thresholds';
/** The most a plan may have (`schemas/synoptic.schema.json`). */
const most = 10;

/** From which reading on a gauge or a bar has another colour. */
export function LimitFields(props: {
  element: PlanElement;
  readOnly: boolean;
  onChange(label: string, command: Command, options?: { readonly merge?: string }): void;
}) {
  const t = useT('app');
  const { element, readOnly, onChange } = props;
  const written = (element as Readonly<Record<string, unknown>>)[key];
  const limits = (Array.isArray(written) ? written : []).filter(isRecord) as readonly Readonly<
    Record<string, unknown>
  >[];
  const set = (next: readonly object[], merge?: string) => {
    onChange(
      'property',
      setField([element.id], { key, usual: undefined }, next.length === 0 ? undefined : next),
      merge === undefined ? undefined : { merge: `${key} ${merge} ${element.id}` },
    );
  };
  const change = (at: number, more: object, merge?: string) => {
    set(
      limits.map((limit, i) => (i === at ? { ...limit, ...more } : limit)),
      merge,
    );
  };
  return (
    <fieldset className="flex flex-col gap-2 text-sm" data-testid="limits" disabled={readOnly}>
      <legend className="mb-1 font-semibold">{t('config.synoptics.limits.title')}</legend>
      {limits.map((limit, i) => (
        <div key={i} className="flex items-center gap-2">
          <NumberField
            inline
            label={t('config.synoptics.limits.from', { number: i + 1 })}
            value={num(limit['value'], 0)}
            disabled={readOnly}
            onChange={(value) => {
              change(i, { value });
            }}
          />
          <ColorInput
            className="h-8 w-8! shrink-0"
            aria-label={t('config.synoptics.limits.colour', { number: i + 1 })}
            value={(str(limit['colour']) ?? '#808080').slice(0, 7).toLowerCase()}
            onChange={(event) => {
              // Choosing a colour tells every colour on the way: one step.
              change(i, { colour: event.target.value }, String(i));
            }}
          />
          <IconButton
            size="sm"
            variant="quiet"
            label={t('config.synoptics.limits.remove', { number: i + 1 })}
            onClick={() => {
              set(limits.filter((_, other) => other !== i));
            }}
          >
            <Trash2 aria-hidden="true" />
          </IconButton>
        </div>
      ))}
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
        disabled={limits.length >= most}
        onClick={() => {
          set([...limits, { value: num(limits.at(-1)?.['value'], 0), colour: '#d97706' }]);
        }}
      >
        {t('config.synoptics.limits.add')}
      </Button>
    </fieldset>
  );
}
