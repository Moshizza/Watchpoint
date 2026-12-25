import type { ApiClient } from '@watchpoint/api-client';
import type { ParameterKind } from '@watchpoint/operation';
import type { LocalizedName } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';

/** A data source with its arguments; the value `{{param.<name>}}` is the value of that parameter (RPT §4). */
export interface DataBinding {
  source: string;
  arguments: Record<string, unknown>;
}

export interface KpiItem {
  label: LocalizedName;
  data: DataBinding;
  column: string;
  aggregate?: string;
  compare?: boolean;
}

export interface TableColumn {
  name: string;
  label?: LocalizedName | null;
}

interface BlockBase {
  id: string;
}

export type ReportBlock =
  | (BlockBase & { type: 'title'; text: LocalizedName; level?: number })
  | (BlockBase & { type: 'text'; markdown: LocalizedName })
  | (BlockBase & { type: 'kpi'; items: KpiItem[] })
  | (BlockBase & {
      type: 'table';
      data: DataBinding;
      columns?: TableColumn[] | null;
      title?: LocalizedName | null;
      maxRows?: number | null;
      totals?: string[] | null;
    })
  | (BlockBase & {
      type: 'chart';
      data: DataBinding;
      kind: string;
      x: string;
      series: string[];
      splitBy?: string | null;
      title?: LocalizedName | null;
    })
  | (BlockBase & { type: 'group'; data: DataBinding; by: string; blocks: ReportBlock[] })
  | (BlockBase & { type: 'pageBreak' });

export type BlockType = ReportBlock['type'];

export const blockTypes: readonly BlockType[] = ['title', 'text', 'kpi', 'table', 'chart', 'group', 'pageBreak'];
export const chartKinds = ['bar', 'stackedBar', 'line', 'area', 'pie', 'heatmap'] as const;
export const aggregates = ['sum', 'average', 'min', 'max', 'first'] as const;

/** How deep groups go (RPT §4). */
export const maxDepth = 3;

/** A parameter as the template stores it. */
export interface TemplateParameter {
  name: string;
  kind: ParameterKind;
  label: LocalizedName;
  default?: unknown;
  required?: boolean;
  options?: string[] | null;
}

export interface TemplateDocument {
  key: string;
  name: LocalizedName;
  description?: LocalizedName | null;
  parameters: TemplateParameter[];
  blocks: ReportBlock[];
  page: { size?: string; orientation?: string; footer?: LocalizedName | null };
}

export interface SourceArgument {
  name: string;
  kind: ParameterKind;
  required?: boolean;
  options?: string[] | null;
}

export interface SourceColumn {
  name: string;
  labelKey: string;
  type: string;
  numeric: boolean;
}

/** A data source of the catalogue (`GET /report-data-sources`). */
export interface DataSource {
  key: string;
  labelKey: string;
  arguments: SourceArgument[];
  columns: SourceColumn[];
  sensitive: boolean;
}

export interface TemplateSummary {
  id: string | null;
  key: string;
  name: LocalizedName;
  description?: LocalizedName | null;
  standard: boolean;
  version: number;
}

export interface TemplateRecord {
  id: string | null;
  standard: boolean;
  version: number;
  document: TemplateDocument;
}

export const emptyName = (): LocalizedName => ({ default: '', translations: {} });

const custom = { 'x-wp-ui': { custom: true } };

export const templateSchema: ObjectSchema = {
  type: 'object',
  required: ['key', 'name', 'blocks'],
  properties: {
    key: { type: 'string', pattern: '^[a-z][a-zA-Z0-9]*(\\.[a-z][a-zA-Z0-9]*){0,4}$', ...custom },
    name: { type: 'object', ...custom },
    description: { type: ['object', 'null'], ...custom } as never,
    parameters: { type: 'array', maxItems: 20, ...custom },
    blocks: { type: 'array', minItems: 1, maxItems: 100, ...custom },
    page: { type: 'object', ...custom },
  },
};

const documents = '/api/v1/report-template-documents';

/** A template by its id or key. */
export async function readTemplate(api: ApiClient, idOrKey: string): Promise<TemplateRecord> {
  return (await api.send<TemplateRecord>('GET', `${documents}/${encodeURIComponent(idOrKey)}`)).body;
}

export const templateObjectType: ConfigObjectType = {
  type: 'reports.template',
  labelKey: 'config.reports.type',
  route: (id) => `/config/report-templates/${id}`,
  read: async (api, id) => {
    const record = await readTemplate(api, id);
    return { content: record.document as unknown as Record<string, unknown>, version: record.version };
  },
  schema: templateSchema,
  lockable: true,
  label: (content) => (content?.['name'] as LocalizedName | undefined)?.default,
};

const bound = /^\{\{\s*param\.([a-zA-Z0-9]+)\s*\}\}$/;

/** The parameter an argument takes its value from, if it does. */
export function parameterOf(value: unknown): string | undefined {
  return typeof value === 'string' ? bound.exec(value)?.[1] : undefined;
}

export const boundTo = (parameter: string): string => `{{param.${parameter}}}`;

/** Chooses a source: an argument is taken from the parameter of its name and kind, or keeps the value it had. */
export function bindSource(
  source: DataSource,
  parameters: readonly TemplateParameter[],
  before?: DataBinding,
  beforeSource?: DataSource,
): DataBinding {
  const kept = (argument: SourceArgument) =>
    beforeSource?.arguments.find((a) => a.name === argument.name)?.kind === argument.kind &&
    argument.kind !== 'enum' &&
    before?.arguments[argument.name] !== undefined;
  return {
    source: source.key,
    arguments: Object.fromEntries(
      source.arguments.flatMap((argument): [string, unknown][] => {
        if (kept(argument)) {
          return [[argument.name, before?.arguments[argument.name]]];
        }
        const parameter =
          parameters.find((p) => p.name === argument.name && p.kind === argument.kind) ??
          (argument.required === true ? parameters.find((p) => p.kind === argument.kind) : undefined);
        return parameter === undefined ? [] : [[argument.name, boundTo(parameter.name)]];
      }),
    ),
  };
}

/** Every id of the blocks, also in groups. */
export function blockIds(blocks: readonly ReportBlock[]): string[] {
  return blocks.flatMap((block) => [block.id, ...(block.type === 'group' ? blockIds(block.blocks) : [])]);
}

/** A name not used yet: `table1`, `table2`… */
export function freeName(prefix: string, used: readonly string[]): string {
  let index = 1;
  while (used.includes(`${prefix}${index}`)) {
    index += 1;
  }
  return `${prefix}${index}`;
}

const noData = (): DataBinding => ({ source: '', arguments: {} });

export const newKpi = (): KpiItem => ({ label: emptyName(), data: noData(), column: '', aggregate: 'sum' });

export function newBlock(type: BlockType, id: string): ReportBlock {
  switch (type) {
    case 'title':
      return { type, id, text: emptyName(), level: 1 };
    case 'text':
      return { type, id, markdown: emptyName() };
    case 'kpi':
      return { type, id, items: [newKpi()] };
    case 'table':
      return { type, id, data: noData() };
    case 'chart':
      return { type, id, data: noData(), kind: 'bar', x: '', series: [] };
    case 'group':
      return { type, id, data: noData(), by: '', blocks: [] };
    default:
      return { type, id };
  }
}

/** A new template: a period to choose and nothing else yet. */
export function newTemplate(periodLabel: string): TemplateDocument {
  return {
    key: '',
    name: emptyName(),
    parameters: [
      {
        name: 'range',
        kind: 'timeRange',
        label: { default: periodLabel, translations: {} },
        default: { relative: 'previousDays:7' },
        required: true,
      },
    ],
    blocks: [],
    page: { size: 'a4', orientation: 'portrait' },
  };
}

/** A copy under a key of the site: `std.*` is for the standard templates. */
export function copyTemplate(
  document: TemplateDocument,
  copyName: (name: string) => string,
  keys: readonly string[],
): TemplateDocument {
  const own = `site.${document.key.split('.').slice(1).join('.') || document.key}`;
  const key = keys.includes(own) ? freeName(own, keys) : own;
  return {
    ...document,
    key,
    name: document.key.startsWith('std.')
      ? document.name
      : { default: copyName(document.name.default), translations: {} },
  };
}
