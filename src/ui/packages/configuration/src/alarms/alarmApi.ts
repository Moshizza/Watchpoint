import type { ApiAnswer, ApiClient } from '@watchpoint/api-client';
import type { DeviceTypeInfo, PropertyInfo } from '@watchpoint/expressions';
import { ifMatch, type LocalizedName } from '../shared/configApi.ts';

/** `RuleScope` (ALM §4.1): every set member narrows the scope; `system` is the system-event scope. */
export interface RuleScope {
  devices?: string[] | null;
  types?: string[] | null;
  categories?: string[] | null;
  locationsSubtree?: string[] | null;
  servers?: string[] | null;
  tagsAll?: string[] | null;
  tagsAny?: string[] | null;
  tagsExclude?: string[] | null;
  system?: boolean;
}

/** `EndMode` (ALM §4.1). */
export type EndMode =
  | { type: 'immediate' }
  | { type: 'event'; kinds: string[] }
  | { type: 'condition'; condition: string }
  | { type: 'manual' };

export interface SequenceStep {
  kinds: string[];
  payloadCondition?: string | null;
  absent: boolean;
}

/** `RuleTrigger` (ALM §4.1), discriminated by `type`. */
export type RuleTrigger =
  | { type: 'state'; condition: string }
  | { type: 'event'; kinds: string[]; payloadCondition?: string | null; end: EndMode }
  | { type: 'health'; connectivity: string[]; anyFaults: string[] }
  | {
      type: 'count';
      kinds: string[];
      payloadCondition?: string | null;
      count: number;
      within: string;
      perDevice: boolean;
      end: EndMode;
    }
  | { type: 'sequence'; steps: SequenceStep[]; within: string; sameDevice: boolean; end: EndMode };

export type TriggerKind = RuleTrigger['type'];
export const triggerKinds: readonly TriggerKind[] = ['state', 'event', 'health', 'count', 'sequence'];
export const connectivityValues = ['online', 'degraded', 'offline', 'unknown'] as const;

export interface LifecyclePolicy {
  acknowledgeRequired: boolean;
  reportRequired: boolean;
  autoCloseWhenResolvedAndAcknowledged: boolean;
  allowCloseWhileActive: boolean;
  repeat: 'counter' | 'newAlarm';
  maxShelve?: string | null;
}

export const escalationWhen = ['notAcknowledged', 'notResolved', 'notClosed', 'repeatedCount'] as const;

export interface EscalationStep {
  after: string;
  when: (typeof escalationWhen)[number];
  raisePriorityTo?: number | null;
  notifyGroups: string[];
  louderSound: boolean;
  repeatCountThreshold?: number | null;
}

export const actionOn = ['raised', 'acknowledged', 'resolved', 'closed', 'escalated'] as const;
export const actionKinds = ['command', 'automation', 'notify', 'snapshot', 'popup', 'bookmark', 'script'] as const;
export type ActionKind = (typeof actionKinds)[number];

export interface AlarmActionSpec {
  on: (typeof actionOn)[number];
  kind: ActionKind;
  parameters: Record<string, unknown>;
}

/**
 * The `alarms.rule` configuration document (CFG §4): the rule as `GET /alarm-rules/{id}` gives it without `id` and
 * `version` (ALM §4.1).
 */
export interface AlarmRuleDocument {
  key: string;
  name: LocalizedName;
  descriptionKeyOrText?: string | null;
  enabled?: boolean;
  templateKey?: string | null;
  scope: RuleScope;
  trigger: RuleTrigger;
  condition?: string | null;
  activeCalendar?: string | null;
  activeCalendarInverted?: boolean;
  priority: number;
  priorityByCalendar?: { calendar: string; priority: number }[];
  startDelay?: string;
  endDelay?: string;
  lifecycle: LifecyclePolicy;
  procedure?: string | null;
  actions?: AlarmActionSpec[];
  escalation?: EscalationStep[];
  audience?: { userGroups: string[]; workstations: string[] };
  display?: Record<string, unknown>;
  evaluateInMaintenance?: boolean;
}

export interface AlarmRuleRecord extends AlarmRuleDocument {
  id: string;
  version: number;
}

/** `RuleOverride` (ALM §4.4): the `alarms.override` document is the record without `id` and `version`. */
export interface RuleOverrideRecord {
  id: string;
  rule: string;
  appliesTo: RuleScope;
  enabled?: boolean | null;
  priority?: number | null;
  startDelay?: string | null;
  endDelay?: string | null;
  procedure?: string | null;
  version: number;
}

export const procedureStepKinds = ['instruction', 'checklist', 'question', 'input', 'call', 'action', 'wait'] as const;
export type ProcedureStepKind = (typeof procedureStepKinds)[number];

export interface ProcedureStepDocument {
  id: string;
  kind: ProcedureStepKind;
  label: LocalizedName;
  mandatory: boolean;
  parameters?: Record<string, unknown> | null;
  branches?: { answer: string; gotoStepId: string }[] | null;
}

/** The `alarms.procedure` document (ALM §12). */
export interface ProcedureDocument {
  name: LocalizedName;
  steps: ProcedureStepDocument[];
}

export interface ProcedureRecord extends ProcedureDocument {
  id: string;
  version: number;
}

/** A priority band of the site (`GET /alarm-settings`, ALM §5). */
export interface PriorityBand {
  name: string;
  min: number;
  max: number;
}

/** The bands of a site without settings (ALM §5 defaults). */
export const defaultPriorityBands: readonly PriorityBand[] = [
  { name: 'critical', min: 1, max: 99 },
  { name: 'high', min: 100, max: 299 },
  { name: 'medium', min: 300, max: 599 },
  { name: 'low', min: 600, max: 899 },
  { name: 'info', min: 900, max: 1000 },
];

/** The band a priority falls in. */
export function bandOf(
  priority: number,
  bands: readonly PriorityBand[] = defaultPriorityBands,
): PriorityBand | undefined {
  return bands.find((band) => priority >= band.min && priority <= band.max);
}

/** `POST /alarm-rules/scope-preview` (ALM §8). */
export interface ScopePreview {
  count: number;
  sample: { id: string; name: string; type: string; location: string }[];
}

/** `POST /alarm-rules/test-condition` (ALM §8). */
export interface ConditionTest {
  value: { k: string; v?: unknown } | null;
  type: string | null;
  diagnostics: {
    severity: 'error' | 'warning';
    code: string;
    start: number;
    length: number;
    args: Record<string, unknown>;
  }[];
}

/** A user group (`GET /user-groups`, RGT). */
export interface UserGroupRecord {
  id: string;
  name: string;
}

/** A type summary (`GET /types`, MDL §7). */
export interface TypeSummary {
  ref: { id: string; version: string };
  role: string;
  category: string;
}

/** The members of a flattened type definition (`GET /types/{id}/versions/{version}`, MDL §4.1) the editor uses. */
export interface TypeDefinition {
  ref: { id: string; version: string };
  category: string;
  lineage: { id: string; version: string }[];
  capabilities: Record<string, unknown>;
  properties: Record<
    string,
    {
      valueType: string;
      enumValues?: { code: string }[];
      itemType?: string | null;
      unit?: string | null;
      history?: { mode: string };
    }
  >;
  events: Record<string, unknown>;
}

/** The checker's view of a type definition (EXP §8 `DeviceTypeInfo`). */
export function typeInfoOf(definition: TypeDefinition): DeviceTypeInfo {
  const properties: Record<string, PropertyInfo> = {};
  for (const [path, property] of Object.entries(definition.properties)) {
    properties[path] = {
      valueType: property.valueType,
      ...(property.enumValues === undefined ? {} : { enumValues: property.enumValues.map((value) => value.code) }),
      ...(property.itemType === undefined ? {} : { itemType: property.itemType }),
      ...(property.unit === undefined ? {} : { unit: property.unit }),
    };
  }
  return {
    id: definition.ref.id,
    capabilities: Object.keys(definition.capabilities),
    properties,
    lineage: definition.lineage.map((ref) => ref.id),
  };
}

/** The document of a stored rule or procedure: the record without `id` and `version` (CFG §4). */
export function documentOf<T extends { id: string; version: number }>(record: T): Omit<T, 'id' | 'version'> {
  const rest: Partial<T> = { ...record };
  delete rest.id;
  delete rest.version;
  return rest as Omit<T, 'id' | 'version'>;
}

const enc = encodeURIComponent;

/** The alarm rule, override and procedure endpoints (ALM §8) and the lookups their editors need. */
export function alarmApi(api: ApiClient) {
  const get = async <T>(path: string): Promise<T> => (await api.send<T>('GET', path)).body;
  return {
    rules: () => get<AlarmRuleRecord[]>('/api/v1/alarm-rules'),
    rule: (id: string) => get<AlarmRuleRecord>(`/api/v1/alarm-rules/${enc(id)}`),
    /** Quick edit (whole document, `If-Match: version`, CFG §6.4). */
    replaceRule: (id: string, document: Record<string, unknown>, version: number): Promise<ApiAnswer> =>
      api.send('PATCH', `/api/v1/alarm-rules/${enc(id)}`, { body: { ...document, id }, headers: ifMatch(version) }),
    overrides: () => get<RuleOverrideRecord[]>('/api/v1/alarm-rule-overrides'),
    procedures: () => get<ProcedureRecord[]>('/api/v1/procedures'),
    procedure: (id: string) => get<ProcedureRecord>(`/api/v1/procedures/${enc(id)}`),
    replaceProcedure: (id: string, document: Record<string, unknown>, version: number): Promise<ApiAnswer> =>
      api.send('PATCH', `/api/v1/procedures/${enc(id)}`, { body: { ...document, id }, headers: ifMatch(version) }),
    settings: () => get<{ bands: PriorityBand[] }>('/api/v1/alarm-settings'),
    scopePreview: (scope: RuleScope) =>
      api
        .send<ScopePreview>('POST', '/api/v1/alarm-rules/scope-preview', { body: scope })
        .then((answer) => answer.body),
    testCondition: (expression: string, deviceId: string) =>
      api
        .send<ConditionTest>('POST', '/api/v1/alarm-rules/test-condition', { body: { expression, deviceId } })
        .then((answer) => answer.body),
    userGroups: () => get<{ items: UserGroupRecord[] }>('/api/v1/user-groups'),
    types: () => get<{ items: TypeSummary[] }>('/api/v1/types?role=device'),
    typeDefinition: (ref: { id: string; version: string }) =>
      get<TypeDefinition>(`/api/v1/types/${enc(ref.id)}/versions/${enc(ref.version)}`),
  };
}

export type AlarmApi = ReturnType<typeof alarmApi>;
