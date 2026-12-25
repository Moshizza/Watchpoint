import { useT } from '@watchpoint/i18n';
import { ParameterField } from '@watchpoint/operation';
import { LocalizedNameInput } from '@watchpoint/ui';
import { createContext, useContext, useId, useState } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useNameText } from '../registry/queries.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { Check, Choice, LongText, OptionalName, OwnProblems } from './fields.tsx';
import { useNumberProperties, useSourceText } from './queries.ts';
import {
  aggregates,
  bindSource,
  blockTypes,
  boundTo,
  chartKinds,
  freeName,
  maxDepth,
  newBlock,
  newKpi,
  parameterOf,
  type BlockType,
  type DataBinding,
  type DataSource,
  type ReportBlock,
  type SourceArgument,
  type SourceColumn,
  type TemplateParameter,
} from './reportTypes.ts';
import { Sortable } from './Sortable.tsx';

/** What the blocks need of the template around them. */
export interface TemplateScope {
  parts: EditorParts;
  parameters: readonly TemplateParameter[];
  sources: readonly DataSource[];
  /** What the preview is tried with. */
  sample: Readonly<Record<string, unknown>>;
  /** The ids that are taken, in all groups. */
  ids: readonly string[];
}

export const TemplateScopeContext = createContext<TemplateScope | undefined>(undefined);

function useScope(): TemplateScope {
  const scope = useContext(TemplateScopeContext);
  if (scope === undefined) {
    throw new Error('TemplateScopeContext is missing');
  }
  return scope;
}

const fixed = ' fixed';

/** The property of the chosen devices: only those with numbers that are kept in the history (RPT §5). */
function PropertyChoice(props: {
  label: string;
  value: unknown;
  data: DataBinding;
  onChange: (value: unknown) => void;
}) {
  const t = useT('app');
  const { parameters, sample } = useScope();
  const devices = props.data.arguments['devices'];
  const parameter = parameters.find((p) => p.name === parameterOf(devices));
  // When the devices are asked, the ones the preview is tried with say which properties there are.
  const chosen = parameter === undefined ? devices : (sample[parameter.name] ?? parameter.default);
  const properties = useNumberProperties(Array.isArray(chosen) ? (chosen as string[]) : []);
  const value = typeof props.value === 'string' ? props.value : '';
  return (
    <div className="flex flex-col gap-1" data-testid="argument-property">
      <Choice
        label={props.label}
        value={value}
        options={properties}
        onChange={(next) => {
          props.onChange(next === '' ? undefined : next);
        }}
      />
      {properties.length === 0 ? <p className="text-xs text-wp-text-muted">{t('config.reports.noProperty')}</p> : null}
    </div>
  );
}

/** One argument: taken from a parameter, a value of its own, or not set. */
function ArgumentField(props: { argument: SourceArgument; value: unknown; onChange: (value: unknown) => void }) {
  const t = useT('app');
  const id = useId();
  const text = useSourceText();
  const nameText = useNameText();
  const { parameters } = useScope();
  const { argument, value } = props;
  const parameter = parameterOf(value);
  const [own, setOwn] = useState(false);
  const mode = parameter !== undefined ? parameter : value !== undefined || own ? fixed : '';
  const label = text.argument(argument.name);
  return (
    <div className="flex flex-wrap items-end gap-2" data-testid={`argument-${argument.name}`}>
      <Choice
        label={label + (argument.required === true ? ' *' : '')}
        value={mode}
        empty={t('config.reports.argument.none')}
        options={[
          ...parameters
            .filter((p) => p.kind === argument.kind)
            .map((p) => ({
              value: p.name,
              text: t('config.reports.argument.parameter', { name: nameText(p.label) || p.name }),
            })),
          { value: fixed, text: t('config.reports.argument.fixed') },
        ]}
        onChange={(next) => {
          setOwn(next === fixed);
          props.onChange(next === '' || next === fixed ? undefined : boundTo(next));
        }}
      />
      {mode !== fixed ? null : argument.kind === 'enum' ? (
        <Choice
          label={t('config.reports.argument.value', { name: label })}
          value={typeof value === 'string' ? value : ''}
          options={(argument.options ?? []).map((option) => ({ value: option, text: text.option(option) }))}
          onChange={(next) => {
            props.onChange(next === '' ? undefined : next);
          }}
        />
      ) : (
        <ParameterField
          id={`${id}-value`}
          parameter={{
            name: argument.name,
            kind: argument.kind,
            label: { default: t('config.reports.argument.value', { name: label }), translations: {} },
            required: true,
          }}
          value={value}
          dates={false}
          calendars={false}
          onChange={props.onChange}
        />
      )}
    </div>
  );
}

/** The source of a block and its arguments. */
function DataEditor(props: { data: DataBinding; path: string; onChange: (data: DataBinding) => void }) {
  const t = useT('app');
  const text = useSourceText();
  const { parts, parameters, sources } = useScope();
  const { data } = props;
  const source = sources.find((s) => s.key === data.source);
  return (
    <div className="flex flex-col gap-2" data-testid="report-data">
      <Choice
        label={t('config.reports.source')}
        value={data.source}
        options={sources.map((s) => ({ value: s.key, text: text.source(s) }))}
        onChange={(key) => {
          const next = sources.find((s) => s.key === key);
          if (next !== undefined) {
            props.onChange(bindSource(next, parameters, data, source));
          }
        }}
      />
      {source?.sensitive === true ? (
        <p className="text-xs text-wp-text-muted">{t('config.reports.sensitive')}</p>
      ) : null}
      {source?.arguments.map((argument) => {
        const value = data.arguments[argument.name];
        const change = (next: unknown) => {
          const rest = Object.fromEntries(Object.entries(data.arguments).filter(([name]) => name !== argument.name));
          props.onChange({ ...data, arguments: next === undefined ? rest : { ...rest, [argument.name]: next } });
        };
        const key = `${source.key}/${argument.name}`;
        return argument.kind === 'property' ? (
          <PropertyChoice
            key={key}
            label={`${text.argument(argument.name)} *`}
            value={value}
            data={data}
            onChange={change}
          />
        ) : (
          <ArgumentField key={key} argument={argument} value={value} onChange={change} />
        );
      })}
      {data.arguments['users'] === undefined && data.arguments['userGroups'] === undefined ? null : (
        <p className="text-xs text-wp-text-muted">{t('config.reports.people')}</p>
      )}
      <OwnProblems parts={parts} path={props.path} />
    </div>
  );
}

function useColumns(data: DataBinding): { all: SourceColumn[]; options: (numeric?: boolean) => Option[] } {
  const { sources } = useScope();
  const text = useSourceText();
  const all = sources.find((s) => s.key === data.source)?.columns ?? [];
  return {
    all,
    options: (numeric = false) =>
      all.filter((c) => !numeric || c.numeric).map((c) => ({ value: c.name, text: text.column(c) })),
  };
}

interface Option {
  value: string;
  text: string;
}

/** Several columns, as boxes to tick; one that the source does not have stays to be taken away. */
function ColumnChecks(props: {
  label: string;
  options: readonly Option[];
  value: readonly string[];
  onChange: (value: string[]) => void;
}) {
  const gone = props.value.filter((name) => !props.options.some((o) => o.value === name));
  return (
    <fieldset className="flex flex-wrap gap-3">
      <legend className="text-xs">{props.label}</legend>
      {[...props.options, ...gone.map((name) => ({ value: name, text: name }))].map((option) => (
        <Check
          key={option.value}
          label={option.text}
          checked={props.value.includes(option.value)}
          onChange={(checked) => {
            props.onChange(
              checked ? [...props.value, option.value] : props.value.filter((name) => name !== option.value),
            );
          }}
        />
      ))}
    </fieldset>
  );
}

type BlockOf<T extends BlockType> = Extract<ReportBlock, { type: T }>;
type PartProps<T extends BlockType> = { block: BlockOf<T>; path: string; onChange: (block: BlockOf<T>) => void };

function KpiEditor({ block, path, onChange }: PartProps<'kpi'>) {
  const t = useT('app');
  const { parts } = useScope();
  const nameText = useNameText();
  const set = (items: BlockOf<'kpi'>['items']) => {
    onChange({ ...block, items });
  };
  return (
    <div className="flex flex-col gap-2">
      <Sortable
        testId="report-figures"
        items={block.items}
        disabled={parts.readOnly}
        keyOf={(_, index) => String(index)}
        nameOf={(item, index) => nameText(item.label) || t('config.reports.figure', { position: index + 1 })}
        onChange={set}
      >
        {(item, index) => (
          <KpiFields
            item={item}
            path={`${path}/items/${index}`}
            onChange={(next) => {
              set(block.items.map((current, at) => (at === index ? next : current)));
            }}
          />
        )}
      </Sortable>
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={block.items.length >= 12}
        onClick={() => {
          // The next figure is mostly of the same data.
          set([
            ...block.items,
            {
              ...newKpi(),
              ...(block.items.at(-1) === undefined
                ? {}
                : { data: (block.items.at(-1) as BlockOf<'kpi'>['items'][number]).data }),
            },
          ]);
        }}
      >
        {t('config.reports.addFigure')}
      </button>
    </div>
  );
}

function KpiFields(props: {
  item: BlockOf<'kpi'>['items'][number];
  path: string;
  onChange: (item: BlockOf<'kpi'>['items'][number]) => void;
}) {
  const t = useT('app');
  const { parts } = useScope();
  const { item } = props;
  const columns = useColumns(item.data);
  return (
    <div className="flex flex-col gap-2">
      <LocalizedNameInput
        label={t('config.reports.label')}
        value={item.label}
        onChange={(label) => {
          props.onChange({ ...item, label: { translations: {}, ...label } });
        }}
      />
      <DataEditor
        data={item.data}
        path={`${props.path}/data`}
        onChange={(data) => {
          props.onChange({ ...item, data });
        }}
      />
      <div className="flex flex-wrap items-end gap-3">
        <Choice
          label={t('config.reports.column')}
          value={item.column}
          options={columns.options(true)}
          onChange={(column) => {
            props.onChange({ ...item, column });
          }}
        />
        <Choice
          label={t('config.reports.aggregate')}
          value={item.aggregate ?? 'sum'}
          options={aggregates.map((a) => ({ value: a, text: t(`config.reports.aggregates.${a}`) }))}
          onChange={(aggregate) => {
            props.onChange({ ...item, aggregate });
          }}
        />
        <Check
          label={t('config.reports.compare')}
          checked={item.compare === true}
          onChange={(compare) => {
            props.onChange({ ...item, compare });
          }}
        />
      </div>
      <OwnProblems parts={parts} path={props.path} shownBelow={['data']} />
    </div>
  );
}

function TableEditor({ block, path, onChange }: PartProps<'table'>) {
  const t = useT('app');
  const id = useId();
  const { parts } = useScope();
  const columns = useColumns(block.data);
  const options = columns.options();
  const chosen = block.columns ?? [];
  const nameOf = (name: string) => options.find((o) => o.value === name)?.text ?? name;
  const left = options.filter((o) => !chosen.some((c) => c.name === o.value));
  const setColumns = (next: typeof chosen | undefined) => {
    onChange({ ...block, columns: next === undefined || next.length === 0 ? null : next });
  };
  return (
    <div className="flex flex-col gap-3">
      <OptionalName
        label={t('config.reports.title')}
        value={block.title}
        onChange={(title) => {
          onChange({ ...block, title: title ?? null });
        }}
      />
      <DataEditor
        data={block.data}
        path={`${path}/data`}
        onChange={(data) => {
          // The columns belong to the source.
          onChange(
            data.source === block.data.source ? { ...block, data } : { ...block, data, columns: null, totals: null },
          );
        }}
      />
      <Check
        label={t('config.reports.allColumns')}
        checked={chosen.length === 0}
        onChange={(all) => {
          setColumns(all ? undefined : options.map((o) => ({ name: o.value })));
        }}
      />
      {chosen.length === 0 ? null : (
        <Sortable
          testId="report-columns"
          items={chosen}
          disabled={parts.readOnly}
          keyOf={(column) => column.name}
          nameOf={(column) => nameOf(column.name)}
          onChange={setColumns}
          head={(column) => <span className="text-sm">{nameOf(column.name)}</span>}
        >
          {(column, index) => (
            <details>
              <summary className="cursor-pointer text-xs">{t('config.reports.heading')}</summary>
              <OptionalName
                label={t('config.reports.heading')}
                value={column.label}
                onChange={(label) => {
                  setColumns(chosen.map((c, at) => (at === index ? { ...c, label: label ?? null } : c)));
                }}
              />
            </details>
          )}
        </Sortable>
      )}
      {chosen.length === 0 || left.length === 0 ? null : (
        <Choice
          label={t('config.reports.addColumn')}
          value=""
          options={left}
          onChange={(name) => {
            setColumns([...chosen, { name }]);
          }}
        />
      )}
      <ColumnChecks
        label={t('config.reports.totals')}
        options={columns.options(true)}
        value={block.totals ?? []}
        onChange={(totals) => {
          onChange({ ...block, totals: totals.length === 0 ? null : totals });
        }}
      />
      <div className="flex flex-col gap-1 text-sm">
        <label htmlFor={`${id}-rows`} className="text-xs">
          {t('config.reports.maxRows')}
        </label>
        <input
          id={`${id}-rows`}
          type="number"
          min={1}
          className={`${fieldClass} w-28`}
          value={block.maxRows ?? ''}
          onChange={(event) => {
            onChange({ ...block, maxRows: event.target.value === '' ? null : event.target.valueAsNumber });
          }}
        />
      </div>
    </div>
  );
}

function ChartEditor({ block, path, onChange }: PartProps<'chart'>) {
  const t = useT('app');
  const columns = useColumns(block.data);
  return (
    <div className="flex flex-col gap-3">
      <OptionalName
        label={t('config.reports.title')}
        value={block.title}
        onChange={(title) => {
          onChange({ ...block, title: title ?? null });
        }}
      />
      <DataEditor
        data={block.data}
        path={`${path}/data`}
        onChange={(data) => {
          onChange(
            data.source === block.data.source
              ? { ...block, data }
              : { ...block, data, x: '', series: [], splitBy: null },
          );
        }}
      />
      <div className="flex flex-wrap items-end gap-3">
        <Choice
          label={t('config.reports.chartKind')}
          value={block.kind}
          options={chartKinds.map((kind) => ({ value: kind, text: t(`config.reports.chartKinds.${kind}`) }))}
          onChange={(kind) => {
            onChange({ ...block, kind });
          }}
        />
        <Choice
          label={t('config.reports.x')}
          value={block.x}
          options={columns.options()}
          onChange={(x) => {
            onChange({ ...block, x });
          }}
        />
        <Choice
          label={t('config.reports.splitBy')}
          value={block.splitBy ?? ''}
          empty={t('config.reports.noSplit')}
          options={columns.options()}
          onChange={(splitBy) => {
            onChange({ ...block, splitBy: splitBy === '' ? null : splitBy });
          }}
        />
      </div>
      <ColumnChecks
        label={t('config.reports.series')}
        options={columns.options(true)}
        value={block.series}
        onChange={(series) => {
          onChange({ ...block, series });
        }}
      />
    </div>
  );
}

function GroupEditor({ block, path, depth, onChange }: PartProps<'group'> & { depth: number }) {
  const t = useT('app');
  const columns = useColumns(block.data);
  return (
    <div className="flex flex-col gap-3">
      <DataEditor
        data={block.data}
        path={`${path}/data`}
        onChange={(data) => {
          onChange(data.source === block.data.source ? { ...block, data } : { ...block, data, by: '' });
        }}
      />
      <Choice
        label={t('config.reports.groupBy')}
        value={block.by}
        options={columns.options()}
        onChange={(by) => {
          onChange({ ...block, by });
        }}
      />
      <p className="text-xs text-wp-text-muted">{t('config.reports.groupHelp', { placeholder: '{{group}}' })}</p>
      <BlocksEditor
        blocks={block.blocks}
        path={`${path}/blocks`}
        depth={depth + 1}
        onChange={(blocks) => {
          onChange({ ...block, blocks });
        }}
      />
    </div>
  );
}

function BlockFields(props: {
  block: ReportBlock;
  path: string;
  depth: number;
  onChange: (block: ReportBlock) => void;
}) {
  const t = useT('app');
  const { block, path, onChange } = props;
  switch (block.type) {
    case 'title':
      return (
        <div className="flex flex-col gap-2">
          <LocalizedNameInput
            label={t('config.reports.text')}
            value={block.text}
            onChange={(text) => {
              onChange({ ...block, text: { translations: {}, ...text } });
            }}
          />
          <Choice
            label={t('config.reports.level')}
            value={String(block.level ?? 1)}
            options={['1', '2', '3'].map((level) => ({ value: level, text: level }))}
            onChange={(level) => {
              onChange({ ...block, level: Number(level) });
            }}
          />
        </div>
      );
    case 'text':
      return (
        <LongText
          label={t('config.reports.markdown')}
          value={block.markdown}
          onChange={(markdown) => {
            onChange({ ...block, markdown });
          }}
        />
      );
    case 'kpi':
      return <KpiEditor block={block} path={path} onChange={onChange} />;
    case 'table':
      return <TableEditor block={block} path={path} onChange={onChange} />;
    case 'chart':
      return <ChartEditor block={block} path={path} onChange={onChange} />;
    case 'group':
      return <GroupEditor block={block} path={path} depth={props.depth} onChange={onChange} />;
    default:
      return null;
  }
}

/** The parts of a block that show their own problems. */
const shownBelow: Partial<Record<BlockType, readonly string[]>> = {
  kpi: ['items'],
  table: ['data'],
  chart: ['data'],
  group: ['data', 'blocks'],
};

/** What stands in the list for a block: its kind and the text that tells it from the others. */
function useBlockName(): (block: ReportBlock) => string {
  const t = useT('app');
  const nameText = useNameText();
  const { sources } = useScope();
  const text = useSourceText();
  return (block) => {
    const kind = t(`config.reports.blocks.${block.type}`);
    const source = 'data' in block ? sources.find((s) => s.key === block.data.source) : undefined;
    const own =
      block.type === 'title'
        ? nameText(block.text)
        : block.type === 'kpi'
          ? block.items.map((item) => nameText(item.label)).join(', ')
          : 'title' in block && block.title != null
            ? nameText(block.title)
            : source === undefined
              ? ''
              : text.source(source);
    return own === '' ? kind : `${kind}: ${own}`;
  };
}

/** The ordered blocks of a template or of a group. */
export function BlocksEditor(props: {
  blocks: readonly ReportBlock[];
  path: string;
  depth: number;
  onChange: (blocks: ReportBlock[]) => void;
}) {
  const t = useT('app');
  const { parts, ids } = useScope();
  const { blocks, depth } = props;
  const nameOf = useBlockName();
  // A new block is open, the ones that were there are closed.
  const [added, setAdded] = useState<string | undefined>(undefined);
  return (
    <div className="flex flex-col gap-2">
      <Sortable
        testId="report-blocks"
        items={blocks}
        disabled={parts.readOnly}
        keyOf={(block) => block.id}
        nameOf={nameOf}
        onChange={props.onChange}
      >
        {(block, index) => (
          <>
            <details open={added === block.id ? true : undefined}>
              <summary className="cursor-pointer text-sm font-medium">{nameOf(block)}</summary>
              <div className="flex flex-col gap-2 pt-2">
                <BlockFields
                  block={block}
                  path={`${props.path}/${index}`}
                  depth={depth}
                  onChange={(next) => {
                    props.onChange(blocks.map((current, at) => (at === index ? next : current)));
                  }}
                />
              </div>
            </details>
            <OwnProblems parts={parts} path={`${props.path}/${index}`} shownBelow={shownBelow[block.type] ?? []} />
          </>
        )}
      </Sortable>
      <Choice
        label={t('config.reports.addBlock')}
        value=""
        options={blockTypes
          .filter((type) => type !== 'group' || depth < maxDepth)
          .map((type) => ({ value: type, text: t(`config.reports.blocks.${type}`) }))}
        onChange={(type) => {
          const id = freeName(type, ids);
          setAdded(id);
          props.onChange([...blocks, newBlock(type as BlockType, id)]);
        }}
      />
    </div>
  );
}
