import type { PropertyInfo } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { useId, useState } from 'react';
import { CelEditor } from '../alarms/CelEditor.tsx';
import { celDiagnostics } from '../alarms/celLanguage.ts';
import { useExpressionText } from '../alarms/queries.ts';
import { fieldClass } from '../registry/fields.tsx';
import { AddDialog } from './AddDialog.tsx';
import { IconField } from './IconField.tsx';
import {
  conditionOf,
  draftOf,
  operatorsOf,
  ruleOf,
  states,
  type ConditionDraft,
  type ConditionKind,
  type Effect,
  type Operator,
  type RuleDraft,
} from './rules.ts';
import type { BoundDevice } from './useBoundDevice.ts';

/** The name of a property or of one of its values in the language of the page, else as the type calls it. */
export function usePropertyText() {
  const text = useExpressionText();
  return (path: string, value?: string) => {
    const [capability, member] = path.split('.');
    const key = `types:capabilities.${capability ?? ''}.properties.${member ?? ''}.${value === undefined ? 'name' : `values.${value}`}`;
    const found = text(key);
    return found === key || found.startsWith('⟦') || key.endsWith(found) ? (value ?? path) : found;
  };
}

/** The value a property is compared with, in the form it has. */
function ValueField(props: {
  draft: ConditionDraft;
  info: PropertyInfo | undefined;
  onValues(values: readonly string[]): void;
}) {
  const t = useT('app');
  const name = usePropertyText();
  const id = useId();
  const { draft, info, onValues } = props;
  if (info?.valueType === 'enum') {
    const codes = [...new Set([...(info.enumValues ?? []), ...draft.values])];
    return (
      <fieldset className="flex flex-col gap-1">
        <legend>{t('config.synoptics.rules.oneOf')}</legend>
        {codes.map((code) => (
          <label key={code} className="flex items-center gap-2">
            <input
              type="checkbox"
              checked={draft.values.includes(code)}
              onChange={(event) => {
                onValues(event.target.checked ? [...draft.values, code] : draft.values.filter((one) => one !== code));
              }}
            />
            {name(draft.property, code)}
          </label>
        ))}
      </fieldset>
    );
  }
  // A comparison by size, or a property that is a number, takes no other value.
  const wrong =
    draft.values.some((one) => one.trim() !== '') &&
    conditionOf(draft, new Map(info && [[draft.property, info]])) === undefined;
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id}>{t('config.synoptics.rules.value')}</label>
      {info?.valueType === 'boolean' ? (
        <select
          id={id}
          className={fieldClass}
          value={draft.values[0] ?? ''}
          onChange={(event) => {
            onValues([event.target.value]);
          }}
        >
          <option value="">{t('config.synoptics.draw.choose')}</option>
          <option value="true">{t('config.alarms.trigger.yes')}</option>
          <option value="false">{t('config.alarms.trigger.no')}</option>
        </select>
      ) : (
        <input
          id={id}
          className={fieldClass}
          maxLength={200}
          aria-invalid={wrong}
          aria-describedby={`${id}-why`}
          // Several values are parted by semicolons; they stand as they are typed and are trimmed when the rule is made.
          value={draft.values.join(';')}
          onChange={(event) => {
            const { value } = event.target;
            onValues(draft.operator === 'in' ? value.split(';') : [value]);
          }}
        />
      )}
      <span id={`${id}-why`} role="status" className="text-wp-state-alarm-fg">
        {wrong ? t('config.synoptics.rules.noNumber') : ''}
      </span>
    </div>
  );
}

function ConditionFields(props: {
  kinds: readonly ConditionKind[];
  draft: ConditionDraft;
  bound: BoundDevice;
  onChange(draft: ConditionDraft): void;
}) {
  const t = useT('app');
  const common = useT('common');
  const name = usePropertyText();
  const { kinds, draft, bound, onChange } = props;
  const set = (to: Partial<ConditionDraft>) => {
    onChange({ ...draft, ...to });
  };
  const info = bound.properties.get(draft.property);
  const operators = [...new Set([...operatorsOf(info), draft.operator])];
  return (
    <>
      <label className="flex flex-col gap-1">
        {t('config.synoptics.rules.condition')}
        <select
          className={fieldClass}
          value={draft.kind}
          onChange={(event) => {
            const kind = event.target.value as ConditionKind;
            set({ kind, ...(kind === 'property' ? { operator: operatorsOf(info)[0] ?? 'equals' } : {}) });
          }}
        >
          {kinds.map((kind) => (
            <option key={kind} value={kind}>
              {t(`config.synoptics.rules.kind.${kind}`)}
            </option>
          ))}
        </select>
      </label>
      {draft.kind === 'state' ? (
        <fieldset className="grid grid-cols-2 gap-1">
          <legend>{t('config.synoptics.rules.states')}</legend>
          {states.map((state) => (
            <label key={state} className="flex items-center gap-2">
              <input
                type="checkbox"
                checked={draft.states.includes(state)}
                onChange={(event) => {
                  set({
                    states: event.target.checked
                      ? [...draft.states, state]
                      : draft.states.filter((one) => one !== state),
                  });
                }}
              />
              {common(`states.${state}`)}
            </label>
          ))}
        </fieldset>
      ) : draft.kind === 'property' ? (
        <>
          <label className="flex flex-col gap-1">
            {t('config.synoptics.rules.property')}
            <select
              className={fieldClass}
              value={draft.property}
              onChange={(event) => {
                const property = event.target.value;
                const [operator = 'equals'] = operatorsOf(bound.properties.get(property));
                set({ property, operator, values: [] });
              }}
            >
              {bound.properties.has(draft.property) ? null : <option value={draft.property}>{draft.property}</option>}
              {[...bound.properties.keys()].map((path) => (
                <option key={path} value={path}>
                  {name(path)}
                </option>
              ))}
            </select>
          </label>
          {operators.length < 2 ? null : (
            <label className="flex flex-col gap-1">
              {t('config.synoptics.rules.comparison')}
              <select
                className={fieldClass}
                value={draft.operator}
                onChange={(event) => {
                  set({ operator: event.target.value as Operator });
                }}
              >
                {operators.map((operator) => (
                  <option key={operator} value={operator}>
                    {t(`config.synoptics.rules.operator.${operator}`)}
                  </option>
                ))}
              </select>
            </label>
          )}
          <ValueField
            draft={draft}
            info={info}
            onValues={(values) => {
              set({ values });
            }}
          />
        </>
      ) : (
        <CelEditor
          label={t('config.synoptics.rules.expression')}
          value={draft.expression}
          env={bound.env}
          expected="bool"
          onChange={(expression) => {
            set({ expression });
          }}
        />
      )}
    </>
  );
}

const colour = /^#[0-9a-f]{6}([0-9a-f]{2})?$/i;

function EffectFields(props: { does: RuleDraft['does']; withIcon: boolean; onChange(does: RuleDraft['does']): void }) {
  const t = useT('app');
  const id = useId();
  const { does, onChange } = props;
  const set = (key: Effect, value: unknown) => {
    onChange({ ...does, [key]: value });
  };
  return (
    <fieldset className="grid grid-cols-[auto_minmax(0,1fr)] items-center gap-2">
      <legend className="mb-1 font-medium">{t('config.synoptics.rules.does')}</legend>
      {(['fill', 'stroke'] as const).map((key) => {
        const value = typeof does[key] === 'string' ? does[key] : '';
        const own = value !== '' && value !== 'state';
        return (
          <div key={key} className="contents">
            <label htmlFor={`${id}-${key}`}>{t(`config.synoptics.properties.${key}`)}</label>
            <div className="flex gap-1">
              <select
                id={`${id}-${key}`}
                className={`${fieldClass} min-w-0 flex-1`}
                value={own ? 'colour' : value}
                onChange={(event) => {
                  const to = event.target.value;
                  set(key, to === '' ? undefined : to === 'colour' ? '#ff0000' : 'state');
                }}
              >
                <option value="">{t('config.synoptics.rules.asEver')}</option>
                <option value="state">{t('config.synoptics.rules.stateColour')}</option>
                <option value="colour">{t('config.synoptics.rules.ownColour')}</option>
              </select>
              {own ? (
                <input
                  type="color"
                  className="h-8 w-8 shrink-0"
                  aria-label={t('config.synoptics.properties.choose', {
                    name: t(`config.synoptics.properties.${key}`),
                  })}
                  value={colour.test(value) ? value.slice(0, 7).toLowerCase() : '#ff0000'}
                  onChange={(event) => {
                    set(key, event.target.value);
                  }}
                />
              ) : null}
            </div>
          </div>
        );
      })}
      {props.withIcon ? (
        <IconField
          value={typeof does.icon === 'string' ? does.icon : undefined}
          none={t('config.synoptics.icons.none')}
          onChange={(icon) => {
            set('icon', icon);
          }}
        />
      ) : null}
      <label htmlFor={`${id}-badge`}>{t('config.synoptics.rules.badge')}</label>
      <input
        id={`${id}-badge`}
        className={fieldClass}
        dir="auto"
        maxLength={32}
        value={typeof does.badge === 'string' ? does.badge : ''}
        onChange={(event) => {
          set('badge', event.target.value);
        }}
      />
      <label htmlFor={`${id}-visibility`}>{t('config.synoptics.rules.visibility')}</label>
      <select
        id={`${id}-visibility`}
        className={fieldClass}
        value={does.visibility === undefined ? '' : String(does.visibility)}
        onChange={(event) => {
          set('visibility', event.target.value === '' ? undefined : event.target.value === 'true');
        }}
      >
        <option value="">{t('config.synoptics.rules.asEver')}</option>
        <option value="false">{t('config.synoptics.rules.hidden')}</option>
        <option value="true">{t('config.synoptics.rules.shown')}</option>
      </select>
      <label className="col-span-2 flex items-center gap-2">
        <input
          type="checkbox"
          checked={does.blink === true}
          onChange={(event) => {
            set('blink', event.target.checked);
          }}
        />
        {t('config.synoptics.rules.blink')}
      </label>
    </fieldset>
  );
}

/** Writes a rule: when it holds, and what the element looks like then. Without effects only the condition is asked for. */
export function RuleDialog(props: {
  title: string;
  kinds: readonly ConditionKind[];
  bound: BoundDevice;
  /** The rule as it is; without one a new one is written. */
  rule: unknown;
  /** The element is a device: its symbol can give way to an icon. */
  withIcon?: boolean;
  /** Only a condition, for when the element is shown at all. */
  conditionOnly?: boolean;
  disabled: boolean;
  onApply(rule: Readonly<Record<string, unknown>>): void;
  onClose(): void;
}) {
  const t = useT('app');
  const { bound, conditionOnly } = props;
  const [draft, setDraft] = useState(() => draftOf(props.rule, bound.properties));
  const when = conditionOf(draft.condition, bound.properties);
  const wrong =
    draft.condition.kind === 'expression' &&
    celDiagnostics(draft.condition.expression, bound.env, 'bool').some((one) => one.severity === 'error');
  const rule = conditionOnly === true ? when && { when } : ruleOf(draft, bound.properties);
  const now = when === undefined || wrong ? undefined : bound.judge(when);
  return (
    <AddDialog
      title={props.title}
      confirm={t('config.synoptics.apply')}
      ready={rule !== undefined && !wrong}
      disabled={props.disabled}
      onClose={props.onClose}
      onSubmit={() => {
        if (rule !== undefined) {
          props.onApply(rule);
        }
      }}
    >
      <ConditionFields
        kinds={props.kinds}
        draft={draft.condition}
        bound={bound}
        onChange={(condition) => {
          setDraft({ ...draft, condition });
        }}
      />
      {props.kinds.includes('property') ? (
        <p role="status" data-testid="rule-now">
          {now === undefined ? '' : t(`config.synoptics.rules.now.${now}`)}
        </p>
      ) : null}
      {conditionOnly === true ? null : (
        <EffectFields
          withIcon={props.withIcon === true}
          does={draft.does}
          onChange={(does) => {
            setDraft({ ...draft, does });
          }}
        />
      )}
      <p role="status">
        {when !== undefined && !wrong && rule === undefined ? t('config.synoptics.rules.needsEffect') : ''}
      </p>
    </AddDialog>
  );
}
