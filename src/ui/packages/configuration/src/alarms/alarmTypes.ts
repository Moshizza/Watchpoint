import type { LocalizedName } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import { alarmApi, documentOf, type AlarmRuleDocument, type ProcedureDocument } from './alarmApi.ts';

/** CFG types of the alarm editors (CFG §4, ALM `AlarmDocuments`). */
export const alarmTypes = {
  rule: 'alarms.rule',
  override: 'alarms.override',
  procedure: 'alarms.procedure',
} as const;

const custom = { 'x-wp-ui': { custom: true } } as const;
const name = {
  type: 'object',
  required: ['default'],
  properties: { default: { type: 'string', minLength: 1, maxLength: 200 } },
  ...custom,
} as const;
const duration = { type: 'string', ...custom } as const;

/**
 * The client-side schema of a rule document: what the form checks before the server compiles the rule (ALM §4.1:
 * key, priority 1–1000, delays). Every field has its own part in the editor.
 */
export const ruleSchema: ObjectSchema = {
  type: 'object',
  required: ['key', 'name', 'scope', 'trigger', 'priority', 'lifecycle'],
  properties: {
    key: { type: 'string', pattern: '^[a-z][a-zA-Z0-9.-]{1,99}$', ...custom },
    name,
    descriptionKeyOrText: { type: 'string', maxLength: 2000, ...custom },
    enabled: { type: 'boolean', default: true, ...custom },
    scope: { type: 'object', ...custom },
    trigger: { type: 'object', ...custom },
    condition: { type: 'string', ...custom },
    activeCalendar: { type: 'string', maxLength: 64, ...custom },
    activeCalendarInverted: { type: 'boolean', ...custom },
    priority: { type: 'integer', minimum: 1, maximum: 1000, ...custom },
    startDelay: duration,
    endDelay: duration,
    lifecycle: { type: 'object', ...custom },
    procedure: { type: 'string', ...custom },
    actions: { type: 'array', ...custom },
    escalation: { type: 'array', ...custom },
    audience: { type: 'object', ...custom },
    evaluateInMaintenance: { type: 'boolean', ...custom },
  },
};

export const overrideSchema: ObjectSchema = {
  type: 'object',
  required: ['rule', 'appliesTo'],
  properties: {
    rule: { type: 'string', ...custom },
    appliesTo: { type: 'object', ...custom },
    enabled: { type: 'boolean', ...custom },
    priority: { type: 'integer', minimum: 1, maximum: 1000, ...custom },
    startDelay: duration,
    endDelay: duration,
    procedure: { type: 'string', ...custom },
  },
};

export const procedureSchema: ObjectSchema = {
  type: 'object',
  required: ['name', 'steps'],
  properties: {
    name,
    steps: { type: 'array', minItems: 1, maxItems: 100, ...custom },
  },
};

/** A new rule's document: a state rule on nothing yet (the user fills the scope and the condition). */
export function newRuleDocument(): AlarmRuleDocument {
  return {
    key: '',
    name: { default: '', translations: {} },
    enabled: true,
    scope: {},
    trigger: { type: 'state', condition: '' },
    priority: 300,
    startDelay: 'PT0S',
    endDelay: 'PT0S',
    lifecycle: {
      acknowledgeRequired: true,
      reportRequired: false,
      autoCloseWhenResolvedAndAcknowledged: true,
      allowCloseWhileActive: false,
      repeat: 'counter',
      maxShelve: null,
    },
    actions: [],
    escalation: [],
    audience: { userGroups: [], workstations: [] },
  };
}

/** A new procedure's document: one instruction step. */
export function newProcedureDocument(): ProcedureDocument {
  return {
    name: { default: '', translations: {} },
    steps: [{ id: 'step-1', kind: 'instruction', label: { default: '', translations: {} }, mandatory: true }],
  };
}

/** A copy of a rule (UIF-U-072): a new key and a name marked as a copy; overrides stay with the original. */
export function duplicateRule(
  rule: AlarmRuleDocument,
  copyName: (name: string) => string,
  keys: readonly string[],
): AlarmRuleDocument {
  let key = `${rule.key}.copy`;
  for (let index = 2; keys.includes(key); index += 1) {
    key = `${rule.key}.copy${index}`;
  }
  const copy: AlarmRuleDocument = {
    ...rule,
    key,
    name: { ...rule.name, default: copyName(rule.name.default), translations: {} },
  };
  delete copy.templateKey;
  return copy;
}

const nameLabel = (content: Record<string, unknown> | undefined) =>
  (content?.['name'] as LocalizedName | undefined)?.default;

export const ruleObjectType: ConfigObjectType = {
  type: alarmTypes.rule,
  labelKey: 'config.alarms.types.rule',
  route: (id) => `/config/alarm-rules/${id}`,
  read: async (api, id) => {
    const rule = await alarmApi(api).rule(id);
    return { content: documentOf(rule) as unknown as Record<string, unknown>, version: rule.version };
  },
  quickEdit: (api, id, content, version) => alarmApi(api).replaceRule(id, content, version),
  schema: ruleSchema,
  label: nameLabel,
};

export const overrideObjectType: ConfigObjectType = {
  type: alarmTypes.override,
  labelKey: 'config.alarms.types.override',
  route: () => '/config/alarm-rules',
  read: async (api, id) => {
    const found = (await alarmApi(api).overrides()).find((candidate) => candidate.id === id);
    if (found === undefined) {
      throw new Error(`override ${id} not found`);
    }
    return { content: documentOf(found) as unknown as Record<string, unknown>, version: found.version };
  },
  schema: overrideSchema,
};

export const procedureObjectType: ConfigObjectType = {
  type: alarmTypes.procedure,
  labelKey: 'config.alarms.types.procedure',
  route: (id) => `/config/procedures/${id}`,
  read: async (api, id) => {
    const procedure = await alarmApi(api).procedure(id);
    return { content: documentOf(procedure) as unknown as Record<string, unknown>, version: procedure.version };
  },
  quickEdit: (api, id, content, version) => alarmApi(api).replaceProcedure(id, content, version),
  schema: procedureSchema,
  lockable: true,
  label: nameLabel,
};

/** The alarm types the configuration extension handles (UIF §9). */
export const alarmObjectTypes: readonly ConfigObjectType[] = [ruleObjectType, overrideObjectType, procedureObjectType];
