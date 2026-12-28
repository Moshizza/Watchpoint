import { useCulture, useT } from '@watchpoint/i18n';
import { useDeviceStates } from '@watchpoint/live';
import { maxDevices, pick, str, type Text } from '@watchpoint/operation/synoptics';
import { memo, useMemo } from 'react';
import type { PlanElement } from './document.ts';

const none: readonly string[] = [];

/** The names of the devices on the plan, the same object while none of them changes: states change many times a second. */
function useDeviceNames(elements: readonly PlanElement[]): string {
  const key = [...new Set(elements.flatMap((e) => (e.type === 'device' ? (str(e.device) ?? []) : [])))].join();
  const ids = useMemo(() => {
    const all = key === '' ? none : key.split(',');
    return all.length > maxDevices ? none : all;
  }, [key]);
  const states = useDeviceStates(ids);
  return JSON.stringify(
    ids.flatMap((id) => {
      const name = states.get(id)?.displayName;
      return name === undefined || name === null ? [] : [[id, name]];
    }),
  );
}

/** The elements a person selects, by name: what is not found on the drawing is found here. */
export function ElementList(props: {
  elements: readonly PlanElement[];
  selection: readonly string[];
  onSelect(ids: readonly string[]): void;
}) {
  return <Listed {...props} names={useDeviceNames(props.elements)} />;
}

const Listed = memo(function Listed(props: Parameters<typeof ElementList>[0] & { names: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { elements, selection, names } = props;
  const devices = useMemo(() => new Map(JSON.parse(names) as [string, string][]), [names]);
  /** Its kind, and what is written on it, or else what it shows. */
  const titleOf = (element: PlanElement) => {
    const said =
      pick((element.label ?? element.text) as Text | undefined, culture) ||
      (element.type === 'widget'
        ? t(`config.synoptics.draw.widget.${str((element as Readonly<Record<string, unknown>>)['widget']) ?? 'text'}`)
        : (devices.get(str(element.device) ?? '') ?? ''));
    const kind = t(`config.synoptics.types.${element.type}`);
    return said === '' ? kind : `${kind} · ${said}`;
  };
  return (
    <label className="flex flex-col gap-1">
      <span className="font-medium">{t('config.synoptics.elements', { count: elements.length })}</span>
      <select
        multiple
        size={12}
        className="rounded border border-wp-border bg-wp-surface p-1"
        value={selection}
        onChange={(event) => {
          props.onSelect([...event.target.options].flatMap((option) => (option.selected ? [option.value] : [])));
        }}
      >
        {elements.map((element) => (
          <option key={element.id} value={element.id}>
            {titleOf(element)}
          </option>
        ))}
      </select>
    </label>
  );
});
