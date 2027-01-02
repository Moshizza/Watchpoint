import type { ApiClient } from '@watchpoint/api-client';
import type { LocalizedName } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import type { FlowDocument } from './flow.ts';

/** The configuration type of an automation (AUT §4). */
export const automationType = 'automations.automation';

/** A document as it is stored. Only what the editor shows is named; everything else is carried along (AUT §9). */
export type AutomationDocument = FlowDocument;

/** A published automation (`GET /automations/documents`). */
export interface AutomationRecord {
  id: string;
  version: number;
  /** False when it was published and cannot run any more: a device type or a right it needs has changed. */
  canRun: boolean;
  document: AutomationDocument;
}

/** A script user an automation can act as (`GET /automations/identities`). */
export interface Identity {
  id: string;
  name: string;
  /** Enabled and valid now. */
  usable: boolean;
}

/** The kinds of triggers the service runs (AUT §4.1). */
export const triggerKinds = [
  'event',
  'property',
  'alarm',
  'commandResult',
  'schedule',
  'maintenance',
  'manual',
  'called',
  'webhook',
] as const;
/** Those the lists know; the editor keeps what it has no form for. */
export const listedTriggers = [...triggerKinds, 'scriptEvent'] as const;
export type TriggerKind = (typeof triggerKinds)[number];
/** Triggers with a device behind them: expressions then know `device`. */
export const deviceTriggers: readonly string[] = ['event', 'property', 'alarm', 'commandResult'];

/** The steps this editor has a form for, in the order they are offered. */
export const editableSteps = [
  'command',
  'raiseAlarm',
  'updateAlarm',
  'comment',
  'closeAlarm',
  'notify',
  'askOperator',
  'showOnScreens',
  'snapshot',
  'bookmark',
  'startAutomation',
  'if',
  'switch',
  'wait',
  'waitUntil',
  'setVariable',
  'repeat',
  'parallel',
  'try',
  'end',
] as const;
export type EditableStep = (typeof editableSteps)[number];

export const valueTypes = ['bool', 'int', 'decimal', 'string'] as const;
export type ValueType = (typeof valueTypes)[number];

const custom = { 'x-wp-ui': { custom: true } } as const;

/** What the form checks itself; the service compiles the whole document when it is saved in the draft (AUT §5). */
export const automationSchema: ObjectSchema = {
  type: 'object',
  required: ['key', 'name', 'identity', 'trigger', 'concurrency', 'nodes'],
  properties: {
    key: { type: 'string', pattern: '^[a-z][a-zA-Z0-9.-]{1,99}$', ...custom },
    name: {
      type: 'object',
      required: ['default'],
      properties: { default: { type: 'string', minLength: 1, maxLength: 200 } },
      ...custom,
    },
    enabled: { type: 'boolean', ...custom },
    safety: { type: 'boolean', ...custom },
    identity: { type: 'string', ...custom },
    location: { type: 'string', ...custom },
    trigger: { type: 'object', ...custom },
    concurrency: { type: 'object', ...custom },
    variables: { type: 'array', maxItems: 50, ...custom },
    nodes: { type: 'array', ...custom },
    edges: { type: 'array', ...custom },
    failurePolicy: { type: 'string', ...custom },
    limits: { type: 'object', ...custom },
  },
};

/** A new automation: switched off, until somebody has looked at it as a whole and switches it on. */
export function newAutomation(): AutomationDocument {
  return {
    key: '',
    name: { default: '', translations: {} },
    enabled: false,
    trigger: { kind: 'event', events: [], scope: {} },
    concurrency: { policy: 'skipIfRunning' },
    variables: [],
    nodes: [],
    edges: [],
    failurePolicy: 'stop',
  };
}

/** A copy: a new key, a name marked as a copy, and switched off, or two automations would do the same at once. */
export function copyAutomation(
  document: AutomationDocument,
  copyName: (name: string) => string,
  keys: readonly string[],
): AutomationDocument {
  const base = `${typeof document['key'] === 'string' ? document['key'] : 'automation'}.copy`.slice(0, 90);
  let key = base;
  for (let count = 2; keys.includes(key); count += 1) {
    key = `${base}${count}`;
  }
  const name = document['name'] as LocalizedName | undefined;
  return {
    ...structuredClone(document),
    key,
    name: { default: copyName(name?.default ?? ''), translations: {} },
    enabled: false,
  };
}

export const listAutomations = async (api: ApiClient): Promise<AutomationRecord[]> =>
  (await api.send<AutomationRecord[]>('GET', '/api/v1/automations/documents')).body;

export const automationObjectType: ConfigObjectType = {
  type: automationType,
  labelKey: 'config.automations.type',
  route: (id) => `/config/automations/${id}`,
  read: async (api, id) => {
    const { body } = await api.send<AutomationRecord>('GET', `/api/v1/automations/documents/${encodeURIComponent(id)}`);
    return { content: body.document, version: body.version };
  },
  schema: automationSchema,
  lockable: true,
  label: (content) => (content?.['name'] as LocalizedName | undefined)?.default,
};
