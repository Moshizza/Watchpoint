import { page, type Handler } from '@watchpoint/operation/testing';
import type { ReactNode } from 'react';
import {
  documentOf,
  type AlarmRuleRecord,
  type ProcedureRecord,
  type RuleOverrideRecord,
  type RuleScope,
  type TypeDefinition,
} from '../alarms/alarmApi.ts';
import { MonacoContext, type CelEditorInstance, type MonacoRuntime } from '../alarms/CelEditor.tsx';
import type { CelMarker, CelModel, CelPosition } from '../alarms/celLanguage.ts';
import { devicesData, renderRegistry, type RegistryOptions } from './registry.tsx';

const n = (text: string) => ({ default: text, translations: {} });

export const alarmPermissions = ['config.registry.view', 'config.alarms.view', 'config.alarms.edit'];

/** A camera with a door contact: a lock flag, a door position, a people count; motion and forced-door events. */
export const cameraType: TypeDefinition = {
  ref: { id: 'acme.camera', version: '1' },
  category: 'video',
  lineage: [{ id: 'acme.camera', version: '1' }],
  capabilities: { lock: {}, doorPosition: {}, occupancy: {} },
  properties: {
    'lock.locked': { valueType: 'boolean' },
    'doorPosition.position': { valueType: 'enum', enumValues: [{ code: 'closed' }, { code: 'open' }] },
    'occupancy.count': { valueType: 'integer' },
  },
  events: { 'doorPosition.forced': {}, 'video.motion': {} },
};

export function rule(id: string, name: string, extra: Partial<AlarmRuleRecord> = {}): AlarmRuleRecord {
  return {
    id,
    key: `rule.${id}`,
    name: n(name),
    enabled: true,
    scope: { types: ['acme.camera'] },
    trigger: { type: 'state', condition: 'device.lock.locked == false' },
    priority: 150,
    lifecycle: {
      acknowledgeRequired: true,
      reportRequired: false,
      autoCloseWhenResolvedAndAcknowledged: true,
      allowCloseWhileActive: false,
      repeat: 'counter',
    },
    actions: [],
    escalation: [],
    audience: { userGroups: [], workstations: [] },
    version: 3,
    ...extra,
  };
}

export const rulesData: AlarmRuleRecord[] = [
  rule('r1', 'Door unlocked'),
  rule('r2', 'Forced door', {
    scope: { locationsSubtree: ['bldg'] },
    trigger: { type: 'event', kinds: ['doorPosition.forced'], end: { type: 'manual' } },
    enabled: false,
    priority: 50,
  }),
  rule('r3', 'Camera offline', {
    scope: { categories: ['video'] },
    trigger: { type: 'health', connectivity: ['offline'], anyFaults: [] },
    priority: 700,
  }),
];

export const overridesData: RuleOverrideRecord[] = [
  { id: 'o1', rule: 'r1', appliesTo: { locationsSubtree: ['lobby'] }, priority: 80, version: 1 },
  { id: 'o2', rule: 'r1', appliesTo: { devices: ['d1'] }, enabled: false, version: 1 },
];

export const proceduresData: ProcedureRecord[] = [
  {
    id: 'p1',
    name: n('Forced door'),
    steps: [
      { id: 'look', kind: 'instruction', label: n('Look at the camera'), mandatory: true },
      {
        id: 'real',
        kind: 'question',
        label: n('Is someone there?'),
        mandatory: true,
        parameters: {
          choices: [
            { value: 'yes', label: n('Yes') },
            { value: 'no', label: n('No') },
          ],
        },
        branches: [{ answer: 'no', gotoStepId: 'close' }],
      },
      {
        id: 'call',
        kind: 'call',
        label: n('Call the guard'),
        mandatory: true,
        parameters: { contactSource: 'location' },
      },
      { id: 'close', kind: 'instruction', label: n('Close the alarm'), mandatory: false },
    ],
    version: 2,
  },
];

export interface AlarmOptions extends RegistryOptions {
  rules?: AlarmRuleRecord[];
  overrides?: RuleOverrideRecord[];
  procedures?: ProcedureRecord[];
  monaco?: FakeMonaco;
}

/** Scope preview the fake server computes: the registry devices the scope's devices/locations/tags pick. */
function preview(scope: RuleScope) {
  const matching = devicesData.filter(
    (d) =>
      (scope.devices == null || scope.devices.includes(d.id)) &&
      (scope.tagsAny == null || scope.tagsAny.some((tag) => d.tags.includes(tag))) &&
      (scope.tagsAll == null || scope.tagsAll.every((tag) => d.tags.includes(tag))) &&
      (scope.tagsExclude == null || !scope.tagsExclude.some((tag) => d.tags.includes(tag))),
  );
  return {
    count: matching.length,
    sample: matching.map((d) => ({ id: d.id, name: d.displayName, type: 'acme.camera', location: d.locationId })),
  };
}

/** Renders the real configuration side with the fake registry plus alarm rules, overrides, procedures and types. */
export async function renderAlarms(options: AlarmOptions = {}) {
  const rules = options.rules ?? rulesData;
  const overrides = options.overrides ?? overridesData;
  const procedures = options.procedures ?? proceduresData;
  const monaco = options.monaco ?? fakeMonaco();
  const alarmObject = (type: string, id: string) =>
    type === 'alarms.rule'
      ? rules.find((r) => r.id === id)
      : type === 'alarms.procedure'
        ? procedures.find((p) => p.id === id)
        : type === 'alarms.override'
          ? overrides.find((o) => o.id === id)
          : undefined;
  const routes: Record<string, Handler> = {
    'GET /api/v1/alarm-rules': () => rules,
    'GET /api/v1/alarm-rules/problems': () => [
      { rule: 'r2', problems: [{ code: 'alarms.rule.types_left_out', path: '/scope', args: { types: 'ac.door' } }] },
    ],
    'GET /api/v1/alarm-rules/{id}': ({ params }) => rules.find((r) => r.id === params['id']) ?? {},
    'GET /api/v1/alarm-rule-overrides': () => overrides,
    'GET /api/v1/procedures': () => procedures,
    'GET /api/v1/procedures/{id}': ({ params }) => procedures.find((p) => p.id === params['id']) ?? {},
    'GET /api/v1/alarm-settings': () => ({
      bands: [
        { name: 'critical', min: 1, max: 99 },
        { name: 'high', min: 100, max: 299 },
        { name: 'medium', min: 300, max: 599 },
        { name: 'low', min: 600, max: 899 },
        { name: 'info', min: 900, max: 1000 },
      ],
    }),
    'POST /api/v1/alarm-rules/scope-preview': ({ body }) => preview(body as RuleScope),
    'POST /api/v1/alarm-rules/test-condition': () => ({ value: { k: 'bool', v: true }, type: 'bool', diagnostics: [] }),
    'GET /api/v1/user-groups': () => ({
      items: [
        { id: 'g1', name: 'Guards' },
        { id: 'g2', name: 'Managers' },
      ],
    }),
    'GET /api/v1/types': () => page([{ ref: cameraType.ref, role: 'device', category: 'video' }]),
    'GET /api/v1/types/{id}/versions/{version}': () => cameraType,
    'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => {
      const found = alarmObject(params['type'] ?? '', params['objectId'] ?? '');
      return found === undefined
        ? { source: 'missing', document: null, liveVersion: null }
        : {
            source: 'live',
            document: {
              ref: { type: params['type'], id: params['objectId'] },
              content: documentOf(found),
              version: found.version,
            },
            liveVersion: found.version,
          };
    },
    ...options.routes,
  };
  const harness = await renderRegistry({
    permissions: alarmPermissions,
    ...options,
    routes,
    extensions: [
      {
        id: 'fake-monaco',
        provider: (children: ReactNode) => (
          <MonacoContext.Provider value={monaco.load}>{children}</MonacoContext.Provider>
        ),
      },
      ...(options.extensions ?? []),
    ],
  });
  return Object.assign(harness, { monaco });
}

/** One fake editor: a textarea in the container, with Monaco's model API over its text. */
class FakeEditor implements CelEditorInstance {
  readonly textarea: HTMLTextAreaElement;
  readonly listeners = new Set<() => void>();
  readOnly = false;
  readonly theme: string;
  readonly model: CelModel;

  constructor(container: HTMLElement, options: Record<string, unknown>) {
    this.textarea = document.createElement('textarea');
    this.theme = String(options['theme'] ?? '');
    this.textarea.value = String(options['value'] ?? '');
    this.textarea.setAttribute('aria-label', String(options['ariaLabel'] ?? ''));
    this.textarea.dataset['language'] = String(options['language'] ?? '');
    this.readOnly = options['readOnly'] === true;
    this.textarea.readOnly = this.readOnly;
    this.textarea.addEventListener('input', () => {
      for (const listener of this.listeners) {
        listener();
      }
    });
    container.appendChild(this.textarea);
    const text = () => this.textarea.value;
    this.model = {
      getValue: text,
      getOffsetAt: (position: CelPosition) => {
        const lines = text().split('\n');
        return (
          lines.slice(0, position.lineNumber - 1).reduce((sum, line) => sum + line.length + 1, 0) + position.column - 1
        );
      },
      getPositionAt: (offset: number) => {
        const before = text().slice(0, offset).split('\n');
        return { lineNumber: before.length, column: (before.at(-1)?.length ?? 0) + 1 };
      },
    };
  }

  getModel() {
    return this.model;
  }
  getValue() {
    return this.textarea.value;
  }
  setValue(value: string) {
    this.textarea.value = value;
    for (const listener of this.listeners) {
      listener();
    }
  }
  onDidChangeModelContent(listener: () => void) {
    this.listeners.add(listener);
    return {
      dispose: () => {
        this.listeners.delete(listener);
      },
    };
  }
  updateOptions(options: { readOnly?: boolean | undefined }) {
    this.readOnly = options.readOnly === true;
    this.textarea.readOnly = this.readOnly;
  }
  dispose() {
    this.textarea.remove();
  }
}

export interface FakeMonaco {
  load: () => Promise<MonacoRuntime>;
  runtime: MonacoRuntime;
  editors: FakeEditor[];
  languages: string[];
  tokens: Map<string, unknown>;
  completion: Map<
    string,
    { provideCompletionItems(model: CelModel, position: CelPosition): { suggestions: unknown[] } }
  >;
  hover: Map<string, { provideHover(model: CelModel, position: CelPosition): unknown }>;
  markers: Map<CelModel, CelMarker[]>;
  /** Those that were set, the last one counts. */
  themes: string[];
}

/**
 * Monaco for tests without a browser. It keeps what it is given and shows none of it: no suggestions, hovers, colours or
 * markers, no keys, and a text that is set all at once. Whether the real one shows them says only a real page: E-022 types
 * an expression key by key and takes a suggestion.
 */
export function fakeMonaco(): FakeMonaco {
  const fake: Omit<FakeMonaco, 'load' | 'runtime'> = {
    editors: [],
    languages: [],
    tokens: new Map(),
    completion: new Map(),
    hover: new Map(),
    markers: new Map(),
    themes: [],
  };
  const runtime: MonacoRuntime = {
    languages: {
      register: (language) => {
        fake.languages.push(language.id);
      },
      setMonarchTokensProvider: (id, language) => {
        fake.tokens.set(id, language);
      },
      setLanguageConfiguration: () => undefined,
      registerCompletionItemProvider: (id, provider) => {
        fake.completion.set(id, provider);
      },
      registerHoverProvider: (id, provider) => {
        fake.hover.set(id, provider);
      },
      CompletionItemKind: { Variable: 4, Property: 9, Function: 1, Keyword: 17, Value: 12, EnumMember: 16 },
    },
    editor: {
      setModelMarkers: (model, _owner, markers) => {
        fake.markers.set(model, markers);
      },
      setTheme: (name) => {
        fake.themes.push(name);
      },
      create: (container, options) => {
        const editor = new FakeEditor(container, options);
        fake.editors.push(editor);
        return editor;
      },
    },
    MarkerSeverity: { Error: 8, Warning: 4 },
  };
  return { ...fake, runtime, load: () => Promise.resolve(runtime) };
}
