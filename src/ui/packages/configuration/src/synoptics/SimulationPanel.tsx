import { useT } from '@watchpoint/i18n';
import { useId } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { useLocationPaths } from '../registry/queries.ts';
import { usePropertyText } from './RuleDialog.tsx';
import { states } from './rules.ts';
import {
  isFire,
  scenarios,
  typeKey,
  usedProperties,
  valueOf,
  type Invented,
  type Known,
  type OverallState,
} from './simulation.ts';
import type { Simulation } from './useSimulation.ts';

/** More at once nobody sets by hand. */
const mostShown = 20;

const changed = <V,>(map: ReadonlyMap<string, V>, key: string, value: V | undefined): ReadonlyMap<string, V> => {
  const next = new Map(map);
  if (value === undefined) {
    next.delete(key);
  } else {
    next.set(key, value);
  }
  return next;
};

function StateField(props: { value: OverallState | undefined; onChange(state: OverallState | undefined): void }) {
  const t = useT('app');
  const common = useT('common');
  return (
    <label className="flex flex-col gap-1">
      {t('config.synoptics.simulation.state')}
      <select
        className={fieldClass}
        value={props.value ?? ''}
        onChange={(event) => {
          props.onChange(states.find((state) => state === event.target.value));
        }}
      >
        <option value="">{t('config.synoptics.simulation.asScenario')}</option>
        {states.map((state) => (
          <option key={state} value={state}>
            {common(`states.${state}`)}
          </option>
        ))}
      </select>
    </label>
  );
}

function ValueField(props: {
  path: string;
  info: { valueType: string; enumValues?: { code: string }[]; unit?: string | null };
  value: string;
  onChange(value: string): void;
}) {
  const t = useT('app');
  const name = usePropertyText();
  const id = useId();
  const { path, info, value, onChange } = props;
  const label = `${name(path)}${info.unit == null ? '' : ` (${info.unit})`}`;
  const choices =
    info.valueType === 'boolean'
      ? [
          { code: 'true', text: t('config.alarms.trigger.yes') },
          { code: 'false', text: t('config.alarms.trigger.no') },
        ]
      : info.valueType === 'enum'
        ? (info.enumValues ?? []).map(({ code }) => ({ code, text: name(path, code) }))
        : undefined;
  const wrong = value.trim() !== '' && valueOf(value, info.valueType) === undefined;
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id}>{label}</label>
      {choices === undefined ? (
        <input
          id={id}
          className={fieldClass}
          maxLength={200}
          aria-invalid={wrong}
          aria-describedby={`${id}-why`}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        />
      ) : (
        <select
          id={id}
          className={fieldClass}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        >
          <option value="">{t('config.synoptics.simulation.noValue')}</option>
          {choices.map(({ code, text }) => (
            <option key={code} value={code}>
              {text}
            </option>
          ))}
        </select>
      )}
      <span id={`${id}-why`} role="status" className="text-wp-state-alarm-fg">
        {wrong ? t(`config.synoptics.simulation.${info.valueType === 'integer' ? 'noInteger' : 'noNumber'}`) : ''}
      </span>
    </div>
  );
}

/** What is invented in the simulation: a scenario for all, then states and values for what is selected (spec SYN §11). */
export function SimulationPanel(props: { simulation: Simulation; selection: readonly string[] }) {
  const t = useT('app');
  const group = useId();
  const paths = useLocationPaths();
  const { invented, items, known, types, reading, unknown, change } = props.simulation;
  if (invented === undefined) {
    return null;
  }
  const to = (more: Partial<Invented>) => {
    change({ ...invented, ...more });
  };
  const selected = new Set(props.selection);
  // Also what is in a group or a smart symbol that is selected.
  const chosen = items.filter((item) => selected.has(item.id.split('/')[0] ?? ''));
  const ids = new Set(chosen.flatMap((item) => [...(item.device === undefined ? [] : [item.device]), ...item.members]));
  const devices = known.filter((device) => ids.has(device.id));
  const zones = [...new Set(chosen.flatMap((item) => item.location ?? []))];
  const setState = (id: string) => (state: OverallState | undefined) => {
    to({ states: changed(invented.states, id, state) });
  };
  const offered = scenarios.filter((one) => one !== 'fire' || known.some((device) => isFire(device, types)));
  const valuesOf = (device: Known) => {
    const type = types.get(typeKey(device));
    const own = invented.values.get(device.id) ?? new Map<string, string>();
    if (type === undefined) {
      return reading ? null : <p role="status">{t('config.synoptics.simulation.noType')}</p>;
    }
    return usedProperties(items, device.id, type).flatMap((path) => {
      const info = type.properties[path];
      return info === undefined
        ? []
        : [
            <ValueField
              key={path}
              path={path}
              info={info}
              value={own.get(path) ?? ''}
              onChange={(value) => {
                const next = changed(own, path, value === '' ? undefined : value);
                to({ values: changed(invented.values, device.id, next) });
              }}
            />,
          ];
    });
  };
  return (
    <section
      aria-label={t('config.synoptics.simulation.title')}
      className="flex flex-col gap-3"
      data-testid="simulation"
    >
      <fieldset className="flex flex-col gap-1">
        <legend className="font-medium">{t('config.synoptics.simulation.scenario')}</legend>
        {offered.map((one) => (
          <label key={one} className="flex items-center gap-2">
            <input
              type="radio"
              name={`${group}-scenario`}
              checked={invented.scenario === one}
              onChange={() => {
                // A scenario is about all of them: states set by hand before it end.
                to({ scenario: one, states: new Map() });
              }}
            />
            {t(`config.synoptics.simulation.scenarios.${one}`)}
          </label>
        ))}
      </fieldset>
      {unknown === 0 ? null : <p role="status">{t('config.synoptics.simulation.unknown', { count: unknown })}</p>}
      {devices.length === 0 && zones.length === 0 ? <p>{t('config.synoptics.simulation.select')}</p> : null}
      {devices.slice(0, mostShown).map((device) => (
        <fieldset key={device.id} className="flex flex-col gap-2 rounded border border-wp-border p-2">
          <legend className="font-medium">{device.name}</legend>
          <StateField value={invented.states.get(device.id)} onChange={setState(device.id)} />
          {valuesOf(device)}
        </fieldset>
      ))}
      {devices.length > mostShown ? (
        <p>{t('config.synoptics.simulation.more', { count: devices.length - mostShown })}</p>
      ) : null}
      {zones.map((location) => (
        <fieldset key={location} className="flex flex-col gap-2 rounded border border-wp-border p-2">
          <legend className="font-medium">{paths.get(location) ?? t('config.synoptics.types.zone')}</legend>
          <StateField value={invented.states.get(location)} onChange={setState(location)} />
        </fieldset>
      ))}
    </section>
  );
}
