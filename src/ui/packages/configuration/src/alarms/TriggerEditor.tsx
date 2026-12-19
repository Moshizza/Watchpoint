import { ExprTypes, type ExpressionEnvironment, type PropertyInfo } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { useId, useMemo, useState } from 'react';
import { buttonClass } from '../shared/Dialog.tsx';
import { fieldClass } from '../registry/fields.tsx';
import {
  connectivityValues,
  triggerKinds,
  type EndMode,
  type RuleTrigger,
  type SequenceStep,
  type TriggerKind,
} from './alarmApi.ts';
import { DurationField } from './alarmFields.tsx';
import { CelEditor } from './CelEditor.tsx';
import {
  builderOperators,
  generateCondition,
  parseCondition,
  propertiesOf,
  type BuilderOperator,
  type BuiltCondition,
  type ConditionRow,
} from './conditionBuilder.ts';
import { useExpressionText } from './queries.ts';
import { eventKindText } from './summary.ts';

/** The functions a rule's expressions may call besides EXP's (ALM `AlarmFunctions`). */
export const alarmFunctions = { linkedState: { argumentCount: 2, result: ExprTypes.listOf(ExprTypes.unknown) } };

/** The expression environment of a rule over the scope's types. */
export function ruleEnvironment(types: ExpressionEnvironment['deviceTypes']): ExpressionEnvironment {
  return { deviceTypes: types, functions: alarmFunctions };
}

/** A new trigger of a kind, keeping the event kinds when both have them. */
export function triggerOf(kind: TriggerKind, previous: RuleTrigger): RuleTrigger {
  const kinds = 'kinds' in previous ? previous.kinds : [];
  const end: EndMode = 'end' in previous ? previous.end : { type: 'immediate' };
  switch (kind) {
    case 'state':
      return { type: 'state', condition: previous.type === 'state' ? previous.condition : '' };
    case 'event':
      return { type: 'event', kinds, payloadCondition: null, end };
    case 'health':
      return { type: 'health', connectivity: ['offline'], anyFaults: [] };
    case 'count':
      return { type: 'count', kinds, payloadCondition: null, count: 3, within: 'PT5M', perDevice: true, end };
    case 'sequence':
      return {
        type: 'sequence',
        steps: [
          { kinds, absent: false },
          { kinds: [], absent: false },
        ],
        within: 'PT1M',
        sameDevice: true,
        end,
      };
  }
}

const maxDelaySeconds = 24 * 3600;

/** A value control fitting the property: a list of codes for enums, yes/no for booleans, text otherwise. */
function ValueInput(props: {
  property: PropertyInfo | undefined;
  propertyPath: string;
  value: string;
  onChange(value: string): void;
  label: string;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const text = useExpressionText();
  const [capability, member] = props.propertyPath.split('.');
  if (props.property?.valueType === 'enum') {
    return (
      <select
        aria-label={props.label}
        className={fieldClass}
        disabled={props.disabled}
        value={props.value}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      >
        <option value="">{t('config.registry.links.pick')}</option>
        {(props.property.enumValues ?? []).map((code) => {
          const key = `types:capabilities.${capability ?? ''}.properties.${member ?? ''}.values.${code}`;
          const label = text(key);
          return (
            <option key={code} value={code}>
              {label === key || label.startsWith('⟦') || label.endsWith(`values.${code}`) ? code : label}
            </option>
          );
        })}
      </select>
    );
  }
  if (props.property?.valueType === 'boolean') {
    return (
      <select
        aria-label={props.label}
        className={fieldClass}
        disabled={props.disabled}
        value={props.value === 'true' ? 'true' : 'false'}
        onChange={(event) => {
          props.onChange(event.target.value);
        }}
      >
        <option value="true">{t('config.alarms.trigger.yes')}</option>
        <option value="false">{t('config.alarms.trigger.no')}</option>
      </select>
    );
  }
  return (
    <input
      aria-label={props.label}
      className={fieldClass}
      disabled={props.disabled}
      inputMode={props.property?.valueType === 'integer' || props.property?.valueType === 'decimal' ? 'decimal' : 'text'}
      value={props.value}
      onChange={(event) => {
        props.onChange(event.target.value);
      }}
    />
  );
}

/** The form-based builder: property, operator, value rows joined by "all" or "any" (UIF-U-075). */
function ConditionRows(props: {
  condition: BuiltCondition;
  properties: ReadonlyMap<string, PropertyInfo>;
  onChange(condition: BuiltCondition): void;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const text = useExpressionText();
  const label = (path: string) => {
    const [capability, member] = path.split('.');
    const key = `types:capabilities.${capability ?? ''}.properties.${member ?? ''}.name`;
    const found = text(key);
    return found === key || found.startsWith('⟦') || found.endsWith('.name') ? path : found;
  };
  const rows = props.condition.rows;
  const setRow = (index: number, row: ConditionRow) => {
    props.onChange({ ...props.condition, rows: rows.map((current, at) => (at === index ? row : current)) });
  };
  const first = [...props.properties.keys()][0] ?? '';
  return (
    <div className="flex flex-col gap-2" data-testid="condition-builder">
      <label className="flex items-center gap-2">
        {t('config.alarms.trigger.join')}
        <select
          className={fieldClass}
          disabled={props.disabled}
          value={props.condition.join}
          onChange={(event) => {
            props.onChange({ ...props.condition, join: event.target.value === '||' ? '||' : '&&' });
          }}
        >
          <option value="&&">{t('config.alarms.trigger.all')}</option>
          <option value="||">{t('config.alarms.trigger.any')}</option>
        </select>
      </label>
      {rows.map((row, index) => (
        <div key={index} className="flex flex-wrap items-center gap-2" data-testid={`condition-row-${index}`}>
          <select
            aria-label={t('config.alarms.trigger.property', { index: index + 1 })}
            className={fieldClass}
            disabled={props.disabled}
            value={row.property}
            onChange={(event) => {
              setRow(index, { ...row, property: event.target.value, value: '' });
            }}
          >
            {props.properties.has(row.property) ? null : <option value={row.property}>{row.property}</option>}
            {[...props.properties.keys()].map((path) => (
              <option key={path} value={path}>
                {label(path)}
              </option>
            ))}
          </select>
          <select
            aria-label={t('config.alarms.trigger.operator', { index: index + 1 })}
            className={fieldClass}
            disabled={props.disabled}
            value={row.operator}
            onChange={(event) => {
              setRow(index, { ...row, operator: event.target.value as BuilderOperator });
            }}
          >
            {builderOperators.map((operator) => (
              <option key={operator} value={operator}>
                {t(`config.alarms.trigger.operators.${operatorKey[operator]}`)}
              </option>
            ))}
          </select>
          <ValueInput
            property={props.properties.get(row.property)}
            propertyPath={row.property}
            value={row.value}
            label={t('config.alarms.trigger.value', { index: index + 1 })}
            disabled={props.disabled}
            onChange={(value) => {
              setRow(index, { ...row, value });
            }}
          />
          <button
            type="button"
            className={buttonClass}
            disabled={props.disabled || rows.length === 1}
            onClick={() => {
              props.onChange({ ...props.condition, rows: rows.filter((_, at) => at !== index) });
            }}
          >
            {t('config.alarms.trigger.removeRow')}
          </button>
        </div>
      ))}
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={props.disabled || first === ''}
        onClick={() => {
          props.onChange({ ...props.condition, rows: [...rows, { property: first, operator: '==', value: '' }] });
        }}
      >
        {t('config.alarms.trigger.addRow')}
      </button>
    </div>
  );
}

const operatorKey: Record<BuilderOperator, string> = {
  '==': 'eq',
  '!=': 'ne',
  '<': 'lt',
  '<=': 'le',
  '>': 'gt',
  '>=': 'ge',
};

/**
 * A boolean condition: the form builder when the expression is representable, else (or on demand) the raw CEL editor.
 * Switching to advanced keeps the expression; back to the builder only when it can show it (UIF-U-076).
 */
export function ConditionField(props: {
  label: string;
  value: string;
  onChange(value: string): void;
  env: ExpressionEnvironment;
  testDevices?: readonly { id: string; name: string }[];
  disabled?: boolean | undefined;
  testId?: string;
}) {
  const t = useT('app');
  const properties = useMemo(() => propertiesOf(props.env.deviceTypes), [props.env]);
  const parsed = props.value.trim() === '' ? undefined : parseCondition(props.value);
  const [advanced, setAdvanced] = useState(props.value.trim() !== '' && parsed === undefined);
  const first = [...properties.keys()][0];
  const built: BuiltCondition =
    parsed ?? { join: '&&', rows: first === undefined ? [] : [{ property: first, operator: '==', value: '' }] };
  const representable = props.value.trim() === '' || parsed !== undefined;
  return (
    <div className="flex flex-col gap-2" data-testid={props.testId ?? 'condition-field'}>
      <div className="flex items-center gap-2">
        <span className="font-medium">{props.label}</span>
        <label className="flex items-center gap-1">
          <input
            type="checkbox"
            role="switch"
            checked={advanced}
            disabled={props.disabled || (advanced && !representable)}
            onChange={(event) => {
              setAdvanced(event.target.checked);
            }}
          />
          {t('config.alarms.trigger.advanced')}
        </label>
        {advanced && !representable ? (
          <span className="text-xs text-wp-text-muted" data-testid="not-representable">
            {t('config.alarms.trigger.notRepresentable')}
          </span>
        ) : null}
      </div>
      {advanced ? (
        <CelEditor
          label={props.label}
          value={props.value}
          onChange={props.onChange}
          env={props.env}
          expected="bool"
          readOnly={props.disabled}
          {...(props.testDevices === undefined ? {} : { testDevices: props.testDevices })}
        />
      ) : (
        <>
          <ConditionRows
            condition={built}
            properties={properties}
            disabled={props.disabled}
            onChange={(condition) => {
              props.onChange(generateCondition(condition, properties));
            }}
          />
          <code dir="ltr" className="text-xs" data-testid="generated-cel">
            {props.value}
          </code>
        </>
      )}
    </div>
  );
}

/** Event kinds: the scope's declared events as checkboxes, plus any other kind typed in (system events…). */
function KindsField(props: {
  label: string;
  value: readonly string[];
  known: readonly string[];
  onChange(kinds: string[]): void;
  disabled?: boolean | undefined;
  testId: string;
}) {
  const t = useT('app');
  const text = useExpressionText();
  const [other, setOther] = useState('');
  const legendId = useId();
  const all = [...new Set([...props.known, ...props.value])];
  return (
    <fieldset className="flex flex-col gap-1" aria-labelledby={legendId} data-testid={props.testId}>
      <legend id={legendId} className="font-medium">
        {props.label}
      </legend>
      <div className="flex flex-wrap gap-2">
        {all.map((kind) => (
          <label key={kind} className="flex items-center gap-1">
            <input
              type="checkbox"
              disabled={props.disabled}
              checked={props.value.includes(kind)}
              onChange={(event) => {
                props.onChange(event.target.checked ? [...props.value, kind] : props.value.filter((k) => k !== kind));
              }}
            />
            {eventKindText(text, kind)}
          </label>
        ))}
      </div>
      <div className="flex items-center gap-2">
        <input
          aria-label={t('config.alarms.trigger.otherKind')}
          className={fieldClass}
          disabled={props.disabled}
          value={other}
          onChange={(event) => {
            setOther(event.target.value);
          }}
        />
        <button
          type="button"
          className={buttonClass}
          disabled={props.disabled || other.trim() === '' || props.value.includes(other.trim())}
          onClick={() => {
            props.onChange([...props.value, other.trim()]);
            setOther('');
          }}
        >
          {t('config.alarms.scope.add')}
        </button>
      </div>
    </fieldset>
  );
}

/** How an event-based alarm ends. */
function EndField(props: {
  value: EndMode;
  onChange(end: EndMode): void;
  events: readonly string[];
  env: ExpressionEnvironment;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const id = useId();
  const end = props.value;
  return (
    <div className="flex flex-col gap-2">
      <label htmlFor={id} className="font-medium">
        {t('config.alarms.trigger.end')}
      </label>
      <select
        id={id}
        className={fieldClass}
        disabled={props.disabled}
        value={end.type}
        onChange={(event) => {
          const type = event.target.value as EndMode['type'];
          props.onChange(
            type === 'event'
              ? { type, kinds: [] }
              : type === 'condition'
                ? { type, condition: '' }
                : { type },
          );
        }}
      >
        {(['immediate', 'event', 'condition', 'manual'] as const).map((type) => (
          <option key={type} value={type}>
            {t(`config.alarms.trigger.ends.${type}`)}
          </option>
        ))}
      </select>
      {end.type === 'event' ? (
        <KindsField
          label={t('config.alarms.trigger.endKinds')}
          value={end.kinds}
          known={props.events}
          disabled={props.disabled}
          testId="end-kinds"
          onChange={(kinds) => {
            props.onChange({ type: 'event', kinds });
          }}
        />
      ) : null}
      {end.type === 'condition' ? (
        <ConditionField
          label={t('config.alarms.trigger.endCondition')}
          value={end.condition}
          env={props.env}
          disabled={props.disabled}
          testId="end-condition"
          onChange={(condition) => {
            props.onChange({ type: 'condition', condition });
          }}
        />
      ) : null}
    </div>
  );
}

/** An optional payload condition of event triggers, as raw CEL (`event.payload…`). */
function PayloadField(props: {
  value: string | null | undefined;
  onChange(value: string | null): void;
  env: ExpressionEnvironment;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  return (
    <CelEditor
      label={t('config.alarms.trigger.payloadCondition')}
      value={props.value ?? ''}
      onChange={(value) => {
        props.onChange(value.trim() === '' ? null : value);
      }}
      env={props.env}
      expected="bool"
      readOnly={props.disabled}
      testId="payload-condition"
    />
  );
}

/**
 * The rule's trigger (UIF §9 TriggerEditor): state (condition builder or raw CEL), event, health, count of events,
 * sequence of events; event triggers say how the alarm ends.
 */
export function TriggerEditor(props: {
  value: RuleTrigger;
  onChange(trigger: RuleTrigger): void;
  env: ExpressionEnvironment;
  events: readonly string[];
  testDevices?: readonly { id: string; name: string }[];
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const kindId = useId();
  const trigger = props.value;
  const set = (next: RuleTrigger) => {
    props.onChange(next);
  };
  return (
    <div className="flex flex-col gap-3 text-sm" data-testid="trigger-editor">
      <div className="flex flex-col gap-1">
        <label htmlFor={kindId} className="font-medium">
          {t('config.alarms.trigger.kind')}
        </label>
        <select
          id={kindId}
          className={fieldClass}
          disabled={props.disabled}
          value={trigger.type}
          onChange={(event) => {
            set(triggerOf(event.target.value as TriggerKind, trigger));
          }}
        >
          {triggerKinds.map((kind) => (
            <option key={kind} value={kind}>
              {t(`config.alarms.trigger.kinds.${kind}`)}
            </option>
          ))}
        </select>
      </div>
      {trigger.type === 'state' ? (
        <ConditionField
          label={t('config.alarms.trigger.condition')}
          value={trigger.condition}
          env={props.env}
          disabled={props.disabled}
          {...(props.testDevices === undefined ? {} : { testDevices: props.testDevices })}
          onChange={(condition) => {
            set({ ...trigger, condition });
          }}
        />
      ) : null}
      {trigger.type === 'event' || trigger.type === 'count' ? (
        <>
          <KindsField
            label={t('config.alarms.trigger.kindsLabel')}
            value={trigger.kinds}
            known={props.events}
            disabled={props.disabled}
            testId="trigger-kinds"
            onChange={(kinds) => {
              set({ ...trigger, kinds });
            }}
          />
          <PayloadField
            value={trigger.payloadCondition}
            env={props.env}
            disabled={props.disabled}
            onChange={(payloadCondition) => {
              set({ ...trigger, payloadCondition });
            }}
          />
        </>
      ) : null}
      {trigger.type === 'count' ? (
        <>
          <label className="flex items-center gap-2">
            {t('config.alarms.trigger.count')}
            <input
              type="number"
              min={2}
              max={1000}
              className={`${fieldClass} w-24`}
              disabled={props.disabled}
              value={trigger.count}
              onChange={(event) => {
                set({ ...trigger, count: Number(event.target.value) });
              }}
            />
          </label>
          <DurationField
            label={t('config.alarms.trigger.within')}
            value={trigger.within}
            maxSeconds={maxDelaySeconds}
            disabled={props.disabled}
            onChange={(within) => {
              set({ ...trigger, within: within ?? 'PT0S' });
            }}
          />
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              disabled={props.disabled}
              checked={trigger.perDevice}
              onChange={(event) => {
                set({ ...trigger, perDevice: event.target.checked });
              }}
            />
            {t('config.alarms.trigger.perDevice')}
          </label>
        </>
      ) : null}
      {trigger.type === 'health' ? (
        <>
          <fieldset className="flex flex-wrap gap-2" data-testid="health-connectivity">
            <legend className="font-medium">{t('config.alarms.trigger.connectivity')}</legend>
            {connectivityValues.map((state) => (
              <label key={state} className="flex items-center gap-1">
                <input
                  type="checkbox"
                  disabled={props.disabled}
                  checked={trigger.connectivity.includes(state)}
                  onChange={(event) => {
                    set({
                      ...trigger,
                      connectivity: event.target.checked
                        ? [...trigger.connectivity, state]
                        : trigger.connectivity.filter((value) => value !== state),
                    });
                  }}
                />
                {t(`config.alarms.connectivity.${state}`)}
              </label>
            ))}
          </fieldset>
          <label className="flex flex-col gap-1">
            {t('config.alarms.trigger.faults')}
            <input
              className={fieldClass}
              disabled={props.disabled}
              value={trigger.anyFaults.join(', ')}
              onChange={(event) => {
                set({
                  ...trigger,
                  anyFaults: event.target.value
                    .split(',')
                    .map((fault) => fault.trim())
                    .filter((fault) => fault !== ''),
                });
              }}
            />
          </label>
        </>
      ) : null}
      {trigger.type === 'sequence' ? (
        <SequenceSteps
          steps={trigger.steps}
          events={props.events}
          disabled={props.disabled}
          onChange={(steps) => {
            set({ ...trigger, steps });
          }}
        />
      ) : null}
      {trigger.type === 'sequence' ? (
        <>
          <DurationField
            label={t('config.alarms.trigger.within')}
            value={trigger.within}
            maxSeconds={maxDelaySeconds}
            disabled={props.disabled}
            onChange={(within) => {
              set({ ...trigger, within: within ?? 'PT0S' });
            }}
          />
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              disabled={props.disabled}
              checked={trigger.sameDevice}
              onChange={(event) => {
                set({ ...trigger, sameDevice: event.target.checked });
              }}
            />
            {t('config.alarms.trigger.sameDevice')}
          </label>
        </>
      ) : null}
      {trigger.type === 'event' || trigger.type === 'count' || trigger.type === 'sequence' ? (
        <EndField
          value={trigger.end}
          events={props.events}
          env={props.env}
          disabled={props.disabled}
          onChange={(end) => {
            set({ ...trigger, end });
          }}
        />
      ) : null}
    </div>
  );
}

/** The steps of a sequence trigger: kinds, and whether the step is an expected event that must not come. */
function SequenceSteps(props: {
  steps: readonly SequenceStep[];
  events: readonly string[];
  onChange(steps: SequenceStep[]): void;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const set = (index: number, step: SequenceStep) => {
    props.onChange(props.steps.map((current, at) => (at === index ? step : current)));
  };
  return (
    <ol className="flex flex-col gap-2" data-testid="sequence-steps">
      {props.steps.map((step, index) => (
        <li key={index} className="flex flex-col gap-1 rounded border border-wp-border p-2">
          <KindsField
            label={t('config.alarms.trigger.stepKinds', { index: index + 1 })}
            value={step.kinds}
            known={props.events}
            disabled={props.disabled}
            testId={`sequence-step-${index}`}
            onChange={(kinds) => {
              set(index, { ...step, kinds });
            }}
          />
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              disabled={props.disabled || index === 0}
              checked={step.absent}
              onChange={(event) => {
                set(index, { ...step, absent: event.target.checked });
              }}
            />
            {t('config.alarms.trigger.absent')}
          </label>
          <button
            type="button"
            className={`${buttonClass} self-start`}
            disabled={props.disabled || props.steps.length <= 2}
            onClick={() => {
              props.onChange(props.steps.filter((_, at) => at !== index));
            }}
          >
            {t('config.alarms.trigger.removeStep')}
          </button>
        </li>
      ))}
      <li>
        <button
          type="button"
          className={buttonClass}
          disabled={props.disabled || props.steps.length >= 5}
          onClick={() => {
            props.onChange([...props.steps, { kinds: [], absent: false }]);
          }}
        >
          {t('config.alarms.trigger.addStep')}
        </button>
      </li>
    </ol>
  );
}
