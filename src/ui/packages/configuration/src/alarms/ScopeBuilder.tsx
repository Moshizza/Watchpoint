import { MoreFound } from '@watchpoint/operation';
import { Plus, X } from 'lucide-react';
import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { Button, Checkbox, IconButton, TextInput, useKeptFocus } from '@watchpoint/ui';
import { useId, useState } from 'react';
import { usePermission } from '../shared/usePermission.ts';
import { LocationSelect } from '../registry/fields.tsx';
import { useLocationPaths, useNameText, useRegistryApi, useTagRecords } from '../registry/queries.ts';
import type { RuleScope } from './alarmApi.ts';
import { useScopePreview, useTypeSummaries } from './queries.ts';

/** Device categories (MDL `Category`), as the API spells them. */
export const deviceCategories = [
  'accessControl',
  'video',
  'intrusion',
  'fire',
  'intercomAudio',
  'perimeter',
  'buildingManagement',
  'smartCity',
  'itInfrastructure',
  'generic',
  'system',
] as const;

type ListMember = 'devices' | 'types' | 'categories' | 'locationsSubtree' | 'tagsAll' | 'tagsAny' | 'tagsExclude';

/** A scope with one list member set; an empty list removes the member (it no longer narrows the scope). */
export function withMember(scope: RuleScope, member: ListMember, values: readonly string[]): RuleScope {
  const next: RuleScope = { ...scope };
  if (values.length === 0) {
    Reflect.deleteProperty(next, member);
  } else {
    next[member] = [...values];
  }
  return next;
}

/** Checkboxes over a fixed set of options for one list member. */
export function MultiPick(props: {
  legend: string;
  options: readonly { id: string; label: string }[];
  value: readonly string[];
  onChange(values: string[]): void;
  disabled?: boolean | undefined;
  testId: string;
}) {
  const legendId = useId();
  return (
    <fieldset className="flex flex-col gap-1" aria-labelledby={legendId} data-testid={props.testId}>
      <legend id={legendId} className="mb-1 font-semibold">
        {props.legend}
      </legend>
      <div className="flex flex-wrap gap-2">
        {props.options.map((option) => (
          <Checkbox
            key={option.id}
            disabled={props.disabled}
            checked={props.value.includes(option.id)}
            onChange={(event) => {
              props.onChange(
                event.target.checked ? [...props.value, option.id] : props.value.filter((value) => value !== option.id),
              );
            }}
          >
            {option.label}
          </Checkbox>
        ))}
      </div>
    </fieldset>
  );
}

/** Devices picked by searching the registry by name. */
export function DevicePick(props: {
  value: readonly string[];
  onChange(values: string[]): void;
  disabled?: boolean | undefined;
  /** What it is called where not several devices are meant. */
  label?: string;
  /** Only devices whose type has this capability. */
  capability?: string;
  /** Only devices of this type. */
  type?: string;
}) {
  const t = useT('app');
  const registry = useRegistryApi();
  const [text, setText] = useState('');
  const searchId = useId();
  const { group, keep } = useKeptFocus<HTMLDivElement>();
  const found = useQuery({
    queryKey: ['alarms', 'deviceSearch', text, props.capability ?? '', props.type ?? ''],
    queryFn: () =>
      registry.devices(
        {
          text,
          ...(props.capability === undefined ? {} : { capability: props.capability }),
          ...(props.type === undefined ? {} : { type: props.type }),
        },
        { limit: 20 },
      ),
    enabled: text.trim().length >= 2,
  });
  const chosen = useQuery({
    queryKey: ['alarms', 'chosenDevices', props.value],
    queryFn: () => Promise.all(props.value.map((id) => registry.device(id).catch(() => undefined))),
    enabled: props.value.length > 0,
  });
  const nameOf = (id: string) => chosen.data?.find((device) => device?.id === id)?.displayName ?? id;
  return (
    <div ref={group} className="flex flex-col gap-1" data-testid="scope-devices">
      <label htmlFor={searchId} className="font-semibold">
        {props.label ?? t('config.alarms.scope.devices')}
      </label>
      <ul className="flex flex-wrap gap-2" data-chosen>
        {props.value.map((id, index) => (
          <li key={id} className="flex items-center gap-1 rounded border border-wp-border bg-wp-surface-raised ps-3">
            {nameOf(id)}
            <IconButton
              size="sm"
              variant="quiet"
              label={t('config.alarms.scope.removeDevice', { name: nameOf(id) })}
              disabled={props.disabled}
              onClick={() => {
                props.onChange(props.value.filter((value) => value !== id));
                keep(index);
              }}
            >
              <X aria-hidden="true" />
            </IconButton>
          </li>
        ))}
      </ul>
      <TextInput
        id={searchId}
        size="sm"
        disabled={props.disabled}
        placeholder={t('config.alarms.scope.searchDevices')}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
        }}
        onKeyDown={(event) => {
          // Enter searches here; it is not the end of the form around it.
          if (event.key === 'Enter') {
            event.preventDefault();
          }
        }}
      />
      <ul className="flex flex-col">
        {(found.data?.items ?? [])
          .filter((device) => !props.value.includes(device.id))
          .map((device) => (
            <li key={device.id}>
              <Button
                size="sm"
                variant="quiet"
                icon={<Plus aria-hidden="true" />}
                onClick={() => {
                  props.onChange([...props.value, device.id]);
                  setText('');
                  keep();
                }}
              >
                {device.displayName}
              </Button>
            </li>
          ))}
      </ul>
      <MoreFound more={found.data?.nextCursor != null} />
    </div>
  );
}

/** Locations whose subtree is in scope. */
export function LocationsPick(props: {
  value: readonly string[];
  onChange(values: string[]): void;
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const paths = useLocationPaths();
  const [adding, setAdding] = useState<string | undefined>(undefined);
  const { group, keep } = useKeptFocus<HTMLDivElement>();
  return (
    <div ref={group} className="flex flex-col gap-1" data-testid="scope-locations">
      <span className="font-semibold">{t('config.alarms.scope.locations')}</span>
      <ul className="flex flex-wrap gap-2" data-chosen>
        {props.value.map((id, index) => (
          <li key={id} className="flex items-center gap-1 rounded border border-wp-border bg-wp-surface-raised ps-3">
            {paths.get(id) ?? id}
            <IconButton
              size="sm"
              variant="quiet"
              label={t('config.alarms.scope.removeLocation', { name: paths.get(id) ?? id })}
              disabled={props.disabled}
              onClick={() => {
                props.onChange(props.value.filter((value) => value !== id));
                keep(index);
              }}
            >
              <X aria-hidden="true" />
            </IconButton>
          </li>
        ))}
      </ul>
      <div className="flex items-center gap-2">
        <LocationSelect
          label={t('config.alarms.scope.addLocation')}
          value={adding}
          empty={t('config.registry.links.pick')}
          exclude={(id) => props.value.includes(id)}
          onChange={setAdding}
        />
        <Button
          size="sm"
          disabled={adding === undefined || props.disabled}
          onClick={() => {
            if (adding !== undefined) {
              props.onChange([...props.value, adding]);
              setAdding(undefined);
              keep();
            }
          }}
        >
          {t('config.alarms.scope.add')}
        </Button>
      </div>
    </div>
  );
}

/** "Matches N devices" and the first 50 by name (UIF-U-074). */
export function ScopeCounter(props: { scope: RuleScope }) {
  const t = useT('app');
  const preview = useScopePreview(props.scope);
  const sample = preview.data?.sample ?? [];
  return (
    <div
      className="flex flex-col gap-1 rounded border border-wp-border bg-wp-surface-raised p-3"
      data-testid="scope-counter"
    >
      <p role="status" aria-live="polite" data-testid="scope-count">
        {preview.data === undefined
          ? t('config.alarms.scope.counting')
          : t('config.alarms.scope.matches', { count: preview.data.count })}
      </p>
      {sample.length === 0 ? null : (
        <ul className="max-h-40 overflow-auto text-xs" data-testid="scope-sample">
          {sample.map((device) => (
            <li key={device.id}>{device.name}</li>
          ))}
        </ul>
      )}
    </div>
  );
}

/**
 * The rule's scope (UIF §9 ScopeBuilder): system events, or devices narrowed by devices, types, categories, location
 * subtrees and tags (all / any / exclude); every member left empty does not narrow. A live counter shows how many
 * devices match.
 */
export function ScopeBuilder(props: {
  value: RuleScope;
  onChange(scope: RuleScope): void;
  readOnly?: boolean | undefined;
  /** For automations (AUT §4): neither events of the system nor devices left out by a tag. */
  devicesOnly?: boolean;
}) {
  const t = useT('app');
  const mayCount = usePermission('config.alarms.view').allowed;
  const tTypes = useT('types');
  const text = useNameText();
  const tags = (useTagRecords().data ?? []).map((tag) => ({ id: tag.id, label: text(tag.name) }));
  const types = (useTypeSummaries().data ?? []).map((summary) => {
    const name = tTypes(`types.${summary.ref.id}.name`);
    return {
      id: summary.ref.id,
      label: name.startsWith('⟦') || name.endsWith(`${summary.ref.id}.name`) ? summary.ref.id : name,
    };
  });
  const scope = props.value;
  const set = (member: ListMember) => (values: string[]) => {
    props.onChange(withMember(scope, member, values));
  };
  const system = scope.system === true;
  return (
    <section
      className="flex flex-col gap-3 text-sm"
      aria-label={t('config.alarms.scope.title')}
      data-testid="scope-builder"
    >
      {props.devicesOnly === true ? null : (
        <Checkbox
          disabled={props.readOnly}
          checked={system}
          onChange={(event) => {
            props.onChange({ ...scope, system: event.target.checked });
          }}
        >
          {t('config.alarms.scope.systemEvents')}
        </Checkbox>
      )}
      <DevicePick value={scope.devices ?? []} onChange={set('devices')} disabled={props.readOnly} />
      <MultiPick
        legend={t('config.alarms.scope.types')}
        options={types}
        value={scope.types ?? []}
        onChange={set('types')}
        disabled={props.readOnly}
        testId="scope-types"
      />
      <MultiPick
        legend={t('config.alarms.scope.categories')}
        options={deviceCategories.map((category) => ({
          id: category,
          label: t(`config.alarms.categories.${category}`),
        }))}
        value={scope.categories ?? []}
        onChange={set('categories')}
        disabled={props.readOnly}
        testId="scope-categories"
      />
      <LocationsPick
        value={scope.locationsSubtree ?? []}
        onChange={set('locationsSubtree')}
        disabled={props.readOnly}
      />
      <MultiPick
        legend={t('config.alarms.scope.tagsAny')}
        options={tags}
        value={scope.tagsAny ?? []}
        onChange={set('tagsAny')}
        disabled={props.readOnly}
        testId="scope-tags-any"
      />
      <MultiPick
        legend={t('config.alarms.scope.tagsAll')}
        options={tags}
        value={scope.tagsAll ?? []}
        onChange={set('tagsAll')}
        disabled={props.readOnly}
        testId="scope-tags-all"
      />
      {props.devicesOnly === true ? null : (
        <MultiPick
          legend={t('config.alarms.scope.tagsExclude')}
          options={tags}
          value={scope.tagsExclude ?? []}
          onChange={set('tagsExclude')}
          disabled={props.readOnly}
          testId="scope-tags-exclude"
        />
      )}
      {
        // The counter asks the alarm rules; it cannot count what only a run knows (a placeholder).
        props.devicesOnly === true && (!mayCount || JSON.stringify(scope).includes('{{')) ? null : (
          <ScopeCounter scope={scope} />
        )
      }
    </section>
  );
}
