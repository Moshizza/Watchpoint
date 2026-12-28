import { useQueries, useQuery } from '@tanstack/react-query';
import type { DeviceTypeInfo, TFunction } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { useEffect, useMemo, useState } from 'react';
import type { LocalizedName } from '../shared/configApi.ts';
import { alarmApi, defaultPriorityBands, typeInfoOf, type RuleScope, type TypeSummary } from './alarmApi.ts';

export interface RuleFault {
  rule: string;
  problems: { code: string; path: string; args: Record<string, unknown> }[];
}

/** The alarm API over the shell's client. */
export function useAlarmApi() {
  const { api } = useOperation();
  return useMemo(() => alarmApi(api), [api]);
}

export const alarmKeys = {
  rules: ['alarms', 'rules'] as const,
  overrides: ['alarms', 'overrides'] as const,
  procedures: ['alarms', 'procedures'] as const,
  settings: ['alarms', 'settings'] as const,
  groups: ['alarms', 'userGroups'] as const,
  types: ['alarms', 'types'] as const,
  type: (id: string, version: string) => ['alarms', 'type', id, version] as const,
  preview: (scope: RuleScope) => ['alarms', 'scopePreview', scope] as const,
};

export function useRuleRecords() {
  const alarms = useAlarmApi();
  return useQuery({ queryKey: alarmKeys.rules, queryFn: () => alarms.rules() });
}

/** The stored rules the server reports as faulty (ALM §4.2), by rule id; empty when the list cannot be read. */
export function useRuleProblems() {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['alarms', 'ruleProblems'],
    queryFn: async () => {
      const get = api.GET as unknown as (path: string) => Promise<{ data: unknown }>;
      return (await get('/api/v1/alarm-rules/problems')).data as RuleFault[];
    },
    retry: false,
  });
}

export function useOverrideRecords() {
  const alarms = useAlarmApi();
  return useQuery({ queryKey: alarmKeys.overrides, queryFn: () => alarms.overrides() });
}

export function useProcedureRecords() {
  const alarms = useAlarmApi();
  return useQuery({ queryKey: alarmKeys.procedures, queryFn: () => alarms.procedures() });
}

interface ManualAutomation {
  id: string;
  name: LocalizedName;
  trigger: string;
  parameters?: { name: string; type: string; required: boolean }[];
}

/** The automations a person can start, for a procedure step; none when the caller may not see them. */
export function useManualAutomations() {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['alarms', 'manualAutomations'],
    queryFn: async () =>
      (await api.send<ManualAutomation[]>('GET', '/api/v1/automations')).body.filter((a) => a.trigger === 'manual'),
    retry: false,
  });
}

/** The site's priority bands; the defaults when the caller may not read the settings (`config.alarms.edit`). */
export function usePriorityBands() {
  const alarms = useAlarmApi();
  const settings = useQuery({
    queryKey: alarmKeys.settings,
    queryFn: async () => {
      try {
        return (await alarms.settings()).bands;
      } catch {
        return [...defaultPriorityBands];
      }
    },
    staleTime: Infinity,
  });
  return settings.data ?? defaultPriorityBands;
}

/** User groups for audiences and escalation notifications; none when the caller may not list them. */
export function useUserGroups() {
  const alarms = useAlarmApi();
  return useQuery({
    queryKey: alarmKeys.groups,
    queryFn: async () => {
      try {
        return (await alarms.userGroups()).items;
      } catch {
        return [];
      }
    },
  }).data;
}

/** The device type summaries of the catalogue. */
export function useTypeSummaries() {
  const alarms = useAlarmApi();
  return useQuery({
    queryKey: alarmKeys.types,
    queryFn: async () => (await alarms.types()).items,
    staleTime: Infinity,
  });
}

/** Whether a type is in a scope's types and categories (the server's `TypesInScope`, ALM §4.3). */
function inScope(summary: TypeSummary, scope: RuleScope, lineage?: readonly string[]): boolean {
  const types = scope.types ?? null;
  const categories = scope.categories ?? null;
  return (
    (types === null || types.some((type) => (lineage ?? [summary.ref.id]).includes(type))) &&
    (categories === null || categories.includes(summary.category))
  );
}

/** What the rule's expressions are checked against: the scope's device types and the event kinds they declare. */
export interface ScopeModel {
  types: DeviceTypeInfo[];
  /** Event kinds (`capability.event`) of the types, sorted. */
  events: string[];
  /** The fields an event of the types carries. */
  payloadOf(event: string): string[];
  /** What a field of an event is, as the first type declares it. */
  fieldOf(event: string, field: string): Record<string, unknown> | undefined;
}

/**
 * The types an expression of the rule is checked against (EXP §8 environment): the catalogue's device types the
 * scope's types and categories allow, as the checker sees them, with their event kinds. Definitions are read once and
 * cached.
 */
export function useScopeModel(scope: RuleScope): ScopeModel {
  const alarms = useAlarmApi();
  const summaries = useTypeSummaries().data ?? [];
  const candidates = summaries.filter(
    (summary) => scope.categories == null || scope.categories.includes(summary.category),
  );
  const definitions = useQueries({
    queries: candidates.map((summary) => ({
      queryKey: alarmKeys.type(summary.ref.id, summary.ref.version),
      queryFn: () => alarms.typeDefinition(summary.ref),
      staleTime: Infinity,
    })),
  });
  const loaded = definitions.map((query) => query.data);
  const key = JSON.stringify([loaded.map((definition) => definition?.ref.id ?? ''), scope.types, scope.categories]);
  return useMemo(() => {
    const inside = loaded
      .filter((definition) => definition !== undefined)
      .filter((definition) =>
        inScope(
          { ref: definition.ref, role: 'device', category: definition.category },
          scope,
          definition.lineage.map((ref) => ref.id),
        ),
      );
    const fieldsOf = (event: string) =>
      inside.map((definition) => {
        const declared = definition.events[event] as
          { payload?: { properties?: Record<string, Record<string, unknown>> } } | undefined;
        return declared?.payload?.properties ?? {};
      });
    return {
      types: inside.map(typeInfoOf),
      events: [...new Set(inside.flatMap((definition) => Object.keys(definition.events)))].sort(),
      payloadOf: (event) => [...new Set(fieldsOf(event).flatMap((fields) => Object.keys(fields)))],
      fieldOf: (event, field) => fieldsOf(event).find((fields) => fields[field] !== undefined)?.[field],
    };
    // `key` stands for the loaded definitions and the scope's filters.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
}

/** A value that follows `value` once it stopped changing for `delayMs`. */
export function useDebounced<T>(value: T, delayMs: number): T {
  const [settled, setSettled] = useState(value);
  useEffect(() => {
    const timer = setTimeout(() => {
      setSettled(value);
    }, delayMs);
    return () => {
      clearTimeout(timer);
    };
  }, [value, delayMs]);
  return settled;
}

/** The live "matches N devices" of a scope (`POST /alarm-rules/scope-preview`, UIF-U-074), debounced while editing. */
export function useScopePreview(scope: RuleScope, delayMs = 300) {
  const alarms = useAlarmApi();
  const settled = useDebounced(scope, delayMs);
  return useQuery({ queryKey: alarmKeys.preview(settled), queryFn: () => alarms.scopePreview(settled) });
}

/** The translation function of the expression services (EXP §8): keys carry their namespace (`types:…`, `app:…`). */
export function useExpressionText(): TFunction {
  const t = useT('app');
  const tTypes = useT('types');
  return useMemo(
    () => (key: string, args?: Record<string, unknown>) =>
      key.startsWith('types:') ? tTypes(key.slice('types:'.length), args) : t(key.replace(/^app:/, ''), args),
    [t, tTypes],
  );
}
