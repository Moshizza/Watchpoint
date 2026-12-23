import type { JSONSchema } from '@watchpoint/ui';
import type { ActionKind } from './alarmApi.ts';

type Flat = Record<string, unknown>;
type Translate = (key: string) => string;

/** The form of one action kind (ALM §14): a flat schema for `SchemaForm`, and the mapping to the API's parameters. */
export interface ActionForm {
  schema(t: Translate): JSONSchema;
  toParameters(flat: Flat): Record<string, unknown>;
  fromParameters(parameters: Record<string, unknown>): Flat;
}

const text = (value: unknown): string => (typeof value === 'string' ? value : '');
const list = (value: unknown): string[] =>
  text(value)
    .split(',')
    .map((item) => item.trim())
    .filter((item) => item !== '');
const joined = (value: unknown): string =>
  Array.isArray(value) ? value.filter((v) => typeof v === 'string').join(', ') : '';
const json = (value: unknown): unknown => {
  const source = text(value).trim();
  if (source === '') {
    return undefined;
  }
  try {
    return JSON.parse(source) as unknown;
  } catch {
    return source;
  }
};
const shown = (value: unknown): string => (value === undefined || value === null ? '' : JSON.stringify(value));
const field = (t: Translate, key: string) => t(`config.alarms.actions.fields.${key}`);

/** Forms per kind; `popup` targets user groups and has its own picker in the editor. */
export const actionForms: Record<Exclude<ActionKind, 'popup'>, ActionForm> = {
  command: {
    schema: (t) => ({
      type: 'object',
      required: ['command'],
      properties: {
        target: {
          type: 'string',
          title: field(t, 'target'),
          enum: ['source', 'device'],
          default: 'source',
          'x-wp-ui': { enumLabels: { source: field(t, 'targetSource'), device: field(t, 'targetDevice') } },
        },
        deviceId: {
          type: 'string',
          title: field(t, 'deviceId'),
          'x-wp-ui': { visibleWhen: { field: 'target', equals: 'device' } },
        },
        command: { type: 'string', title: field(t, 'command') },
        arguments: { type: 'string', title: field(t, 'arguments') },
      },
    }),
    toParameters: (flat) => ({
      target: flat['target'] === 'device' ? { deviceId: text(flat['deviceId']) } : 'source',
      command: text(flat['command']),
      ...(json(flat['arguments']) === undefined ? {} : { arguments: json(flat['arguments']) }),
    }),
    fromParameters: (p) => {
      const target = p['target'];
      const device =
        typeof target === 'object' && target !== null ? (target as Record<string, unknown>)['deviceId'] : undefined;
      return {
        target: device === undefined ? 'source' : 'device',
        deviceId: text(device),
        command: text(p['command']),
        arguments: shown(p['arguments']),
      };
    },
  },
  automation: {
    schema: (t) => ({
      type: 'object',
      required: ['automationId'],
      properties: {
        automationId: { type: 'string', title: field(t, 'automationId') },
        parameters: { type: 'string', title: field(t, 'parameters') },
      },
    }),
    toParameters: (flat) => ({ automationId: text(flat['automationId']), parameters: json(flat['parameters']) ?? {} }),
    fromParameters: (p) => ({ automationId: text(p['automationId']), parameters: shown(p['parameters']) }),
  },
  notify: {
    schema: (t) => ({
      type: 'object',
      properties: {
        channels: { type: 'string', title: field(t, 'channels') },
        recipients: { type: 'string', title: field(t, 'recipients') },
        template: { type: 'string', title: field(t, 'template') },
      },
    }),
    toParameters: (flat) => ({
      channels: list(flat['channels']),
      recipients: list(flat['recipients']),
      template: text(flat['template']),
    }),
    fromParameters: (p) => ({
      channels: joined(p['channels']),
      recipients: joined(p['recipients']),
      template: text(p['template']),
    }),
  },
  snapshot: {
    schema: (t) => ({
      type: 'object',
      properties: { cameras: { type: 'string', title: field(t, 'cameras'), default: 'linked' } },
    }),
    toParameters: (flat) => ({
      cameras: text(flat['cameras']) === 'linked' || text(flat['cameras']) === '' ? 'linked' : list(flat['cameras']),
    }),
    fromParameters: (p) => ({ cameras: p['cameras'] === 'linked' ? 'linked' : joined(p['cameras']) }),
  },
  bookmark: {
    schema: (t) => ({
      type: 'object',
      properties: {
        cameras: { type: 'string', title: field(t, 'cameras'), default: 'linked' },
        text: { type: 'string', title: field(t, 'text') },
      },
    }),
    toParameters: (flat) => ({
      cameras: text(flat['cameras']) === 'linked' || text(flat['cameras']) === '' ? 'linked' : list(flat['cameras']),
      text: text(flat['text']),
    }),
    fromParameters: (p) => ({
      cameras: p['cameras'] === 'linked' ? 'linked' : joined(p['cameras']),
      text: text(p['text']),
    }),
  },
  script: {
    schema: (t) => ({
      type: 'object',
      required: ['scriptId', 'function'],
      properties: {
        scriptId: { type: 'string', title: field(t, 'scriptId') },
        function: { type: 'string', title: field(t, 'function') },
      },
    }),
    toParameters: (flat) => ({ scriptId: text(flat['scriptId']), function: text(flat['function']) }),
    fromParameters: (p) => ({ scriptId: text(p['scriptId']), function: text(p['function']) }),
  },
};
