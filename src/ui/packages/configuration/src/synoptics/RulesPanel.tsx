import { useT } from '@watchpoint/i18n';
import { str } from '@watchpoint/operation/synoptics';
import { ArrowUp, Pencil, Trash2, type LucideIcon } from 'lucide-react';
import { useState } from 'react';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import type { PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { setField, type Field } from './properties.ts';
import { RuleDialog } from './RuleDialog.tsx';
import { conditionKinds, effects, hasRules, mostRules, rulesOf } from './rules.ts';
import { useBoundDevice } from './useBoundDevice.ts';

/** Members that are set here and have no field of their own. */
const appearance = { key: 'appearance', usual: undefined } as Field;
const visibleWhen = { key: 'visibleWhen', usual: undefined } as Field;

type Open = { readonly kind: 'rule'; readonly index: number | undefined } | { readonly kind: 'visible' };

/** What an element looks like in which state: for each thing the first rule that holds says it (spec SYN §4.2). */
export function RulesPanel(props: {
  element: PlanElement;
  readOnly: boolean;
  onChange(label: string, command: Command): void;
}) {
  const t = useT('app');
  const { element, readOnly, onChange } = props;
  const kinds = conditionKinds(element);
  const bound = useBoundDevice(str(element.device));
  const [open, setOpen] = useState<Open>();
  const rules = rulesOf(element);
  const shown = element.visibleWhen;
  if (kinds.length === 0 && shown === undefined && rules.length === 0) {
    return null;
  }
  const set = (field: Field, value: unknown) => {
    onChange('rule', setField([element.id], field, value));
  };
  const setRules = (next: readonly unknown[]) => {
    set(appearance, next.length === 0 ? undefined : next);
  };
  const off = readOnly || !bound.ready || kinds.length === 0;
  const button = (label: string, Icon: LucideIcon, disabled: boolean, onClick: () => void) => (
    <button
      type="button"
      className="rounded p-1 hover:bg-wp-surface-raised disabled:opacity-40"
      aria-label={label}
      title={label}
      disabled={disabled}
      onClick={onClick}
    >
      <Icon aria-hidden className="size-4" />
    </button>
  );
  /** A rule in short: its condition, and what it does. */
  const inShort = (rule: Readonly<Record<string, unknown>>) => {
    const when = rule['when'] as Readonly<Record<string, unknown>> | undefined;
    const kind =
      when?.['property'] !== undefined ? 'property' : when?.['expression'] !== undefined ? 'expression' : 'state';
    const does = effects
      .filter((key) => rule[key] !== undefined)
      .map((key) => t(`config.synoptics.rules.effect.${key}`));
    return `${t(`config.synoptics.rules.kind.${kind}`)}${does.length === 0 ? '' : `: ${does.join(', ')}`}`;
  };
  return (
    <fieldset className="flex flex-col gap-1 text-sm" data-testid="rules">
      <legend className="mb-1 font-medium">{t('config.synoptics.rules.title', { count: rules.length })}</legend>
      {bound.error === undefined ? null : <PageError error={bound.error} />}
      <ol>
        {rules.map((rule, index) => {
          const number = index + 1;
          return (
            <li key={index} className="flex items-center">
              <span className="min-w-0 flex-1 truncate" title={inShort(rule)}>
                {`${String(number)}. ${inShort(rule)}`}
              </span>
              {button(t('config.synoptics.rules.up', { number }), ArrowUp, readOnly || index === 0, () => {
                setRules(rules.toSpliced(index, 1).toSpliced(index - 1, 0, rule));
              })}
              {button(t('config.synoptics.rules.change', { number }), Pencil, off, () => {
                setOpen({ kind: 'rule', index });
              })}
              {button(t('config.synoptics.rules.remove', { number }), Trash2, readOnly, () => {
                setRules(rules.toSpliced(index, 1));
              })}
            </li>
          );
        })}
      </ol>
      <div className="flex flex-wrap gap-1">
        {hasRules(element) ? (
          <button
            type="button"
            className={buttonClass}
            disabled={off || rules.length >= mostRules}
            onClick={() => {
              setOpen({ kind: 'rule', index: undefined });
            }}
          >
            {t('config.synoptics.rules.add')}
          </button>
        ) : null}
        <button
          type="button"
          className={buttonClass}
          disabled={off}
          onClick={() => {
            setOpen({ kind: 'visible' });
          }}
        >
          {t('config.synoptics.rules.visibleWhen')}
        </button>
        {shown === undefined ? null : (
          <button
            type="button"
            className={buttonClass}
            disabled={readOnly}
            onClick={() => {
              set(visibleWhen, undefined);
            }}
          >
            {t('config.synoptics.rules.always')}
          </button>
        )}
      </div>
      {open === undefined ? null : (
        <RuleDialog
          title={t(`config.synoptics.rules.${open.kind === 'visible' ? 'visible' : 'one'}`)}
          kinds={kinds}
          withIcon={props.element.type === 'device'}
          bound={bound}
          rule={open.kind === 'visible' ? { when: shown } : open.index === undefined ? undefined : rules[open.index]}
          conditionOnly={open.kind === 'visible'}
          disabled={readOnly}
          onApply={(rule) => {
            if (open.kind === 'visible') {
              set(visibleWhen, rule['when']);
            } else {
              setRules(open.index === undefined ? [...rules, rule] : rules.toSpliced(open.index, 1, rule));
            }
            setOpen(undefined);
          }}
          onClose={() => {
            setOpen(undefined);
          }}
        />
      )}
    </fieldset>
  );
}
