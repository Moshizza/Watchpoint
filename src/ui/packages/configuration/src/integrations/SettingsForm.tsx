import { useCulture, useT } from '@watchpoint/i18n';
import { SchemaForm, type JSONSchema, type JSONSchemaProperty } from '@watchpoint/ui';
import { useId, useRef, useState } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { parseCsv } from '../registry/ImportExportDialog.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import type { ConnectorSettings, SecretField } from './integrationsApi.ts';
import {
  cellValue,
  durationSeconds,
  isShown,
  itemsOf,
  rowsOfCsv,
  tableColumns,
  type SettingsField,
  type SettingsProperty,
  type SettingsValues,
} from './settings.ts';
import { useIntegrationTexts } from './texts.ts';

/** The connector a form belongs to: names its texts. */
export interface ConnectorRef {
  packageId: string;
  serverType: string;
}

const units = [
  { id: 'h', seconds: 3600 },
  { id: 'min', seconds: 60 },
  { id: 's', seconds: 1 },
  { id: 'ms', seconds: 0.001 },
] as const;

type Unit = (typeof units)[number]['id'];

/** The largest unit in which the duration is a whole number. */
function unitOf(seconds: number | undefined): Unit {
  if (seconds === undefined || seconds === 0) {
    return 's';
  }
  return units.find((unit) => Number.isInteger(Number((seconds / unit.seconds).toFixed(6))))?.id ?? 's';
}

const isoOf = (amount: number, unit: Unit) =>
  unit === 'h' ? `PT${amount}H` : unit === 'min' ? `PT${amount}M` : `PT${unit === 'ms' ? amount / 1000 : amount}S`;

/** A duration as an amount and a unit: connectors use fractions of a second as well as hours. */
export function DurationField(props: {
  id?: string;
  label?: string;
  value: string | undefined;
  onChange(iso: string | undefined): void;
}) {
  const t = useT('app');
  const seconds = props.value === undefined ? undefined : durationSeconds(props.value);
  const [unit, setUnit] = useState<Unit>(() => unitOf(seconds));
  const scale = units.find((candidate) => candidate.id === unit)?.seconds ?? 1;
  const amount = seconds === undefined ? '' : String(Number((seconds / scale).toFixed(6)));
  const change = (text: string, next: Unit) => {
    const number = Number(text);
    // No exponent notation in an ISO duration.
    props.onChange(text === '' || Number.isNaN(number) || number < 0 ? undefined : isoOf(number, next));
  };
  return (
    <div className="flex items-center gap-2">
      <input
        id={props.id}
        aria-label={props.label}
        type="number"
        min="0"
        step="any"
        className={`${fieldClass} w-28`}
        value={amount}
        onChange={(event) => {
          change(event.target.value, unit);
        }}
      />
      <select
        aria-label={t('config.integrations.settings.unit')}
        className={fieldClass}
        value={unit}
        onChange={(event) => {
          const next = event.target.value as Unit;
          setUnit(next);
          change(amount, next);
        }}
      >
        {units.map((candidate) => (
          <option key={candidate.id} value={candidate.id}>
            {t(`config.integrations.settings.units.${candidate.id}`)}
          </option>
        ))}
      </select>
    </div>
  );
}

function EnumSelect(props: {
  id?: string;
  label?: string;
  property: SettingsProperty;
  value: unknown;
  onChange(value: unknown): void;
}) {
  const values = props.property.enum ?? [];
  const known = values.some((candidate) => candidate === props.value);
  return (
    <select
      id={props.id}
      aria-label={props.label}
      className={fieldClass}
      value={known ? String(props.value) : ''}
      onChange={(event) => {
        props.onChange(values.find((candidate) => String(candidate) === event.target.value));
      }}
    >
      {known && props.property.default !== undefined ? null : <option value="" />}
      {values.map((value) => (
        <option key={String(value)} value={String(value)}>
          {String(value)}
        </option>
      ))}
    </select>
  );
}

/** A value without a form of its own, as JSON; text that does not parse is reported and keeps the form unsent. */
function JsonField(props: {
  id?: string;
  label?: string;
  value: unknown;
  onChange(value: unknown): void;
  onInvalid(invalid: boolean): void;
}) {
  const t = useT('app');
  const [text, setText] = useState(() => (props.value === undefined ? '' : JSON.stringify(props.value, null, 2)));
  const [broken, setBroken] = useState(false);
  return (
    <div className="flex flex-col gap-1">
      <textarea
        id={props.id}
        aria-label={props.label}
        rows={4}
        dir="ltr"
        spellCheck={false}
        aria-invalid={broken}
        className={`${fieldClass} font-mono`}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
          let value: unknown;
          let failed = false;
          try {
            value = event.target.value.trim() === '' ? undefined : (JSON.parse(event.target.value) as unknown);
          } catch {
            failed = true;
          }
          setBroken(failed);
          props.onInvalid(failed);
          if (!failed) {
            props.onChange(value);
          }
        }}
      />
      <FieldProblems messages={broken ? [t('config.integrations.settings.notJson')] : []} />
    </div>
  );
}

/** A list of texts, one per line. */
function ListField(props: { id?: string; value: unknown; onChange(value: unknown): void }) {
  const t = useT('app');
  const [text, setText] = useState(() => (Array.isArray(props.value) ? props.value.join('\n') : ''));
  return (
    <div className="flex flex-col gap-1">
      <textarea
        id={props.id}
        rows={3}
        className={fieldClass}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
          props.onChange(
            event.target.value
              .split('\n')
              .map((line) => line.trim())
              .filter((line) => line !== ''),
          );
        }}
      />
      <span className="text-xs text-wp-text-muted">{t('config.integrations.settings.onePerLine')}</span>
    </div>
  );
}

/** One scalar cell of a table. */
function Cell(props: { label: string; property: SettingsProperty; value: unknown; onChange(value: unknown): void }) {
  const { property, value } = props;
  if (property.enum !== undefined) {
    return <EnumSelect label={props.label} property={property} value={value} onChange={props.onChange} />;
  }
  if (property.type === 'boolean') {
    return (
      <input
        type="checkbox"
        aria-label={props.label}
        checked={value === true}
        onChange={(event) => {
          props.onChange(event.target.checked);
        }}
      />
    );
  }
  if (property.type === 'duration') {
    return (
      <DurationField
        label={props.label}
        value={typeof value === 'string' ? value : undefined}
        onChange={props.onChange}
      />
    );
  }
  const numeric = property.type === 'integer' || property.type === 'number';
  return (
    <input
      type={numeric ? 'number' : 'text'}
      aria-label={props.label}
      className={`${fieldClass} w-full min-w-24`}
      value={value === undefined || value === null ? '' : String(value as string | number)}
      placeholder={property.default === undefined ? '' : String(property.default as string | number)}
      onChange={(event) => {
        // Text keeps its spaces while it is typed; an empty cell is no value.
        const text = event.target.value;
        props.onChange(numeric ? cellValue(property, text) : text === '' ? undefined : text);
      }}
    />
  );
}

/** Rows shown before "show more": a connector may list thousands of devices. */
const pageRows = 50;

type Row = Record<string, unknown>;

/** A list of objects as a table (targets, agents…): add, edit, remove, everything else of a row as JSON, CSV import. */
function TableField(props: {
  id?: string;
  field: SettingsField;
  connector: ConnectorRef;
  value: unknown;
  errors: Readonly<Record<string, string>>;
  onChange(value: unknown): void;
  onInvalid(invalid: boolean): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const { culture } = useCulture();
  const file = useRef<HTMLInputElement>(null);
  const { field, connector } = props;
  const rows = Array.isArray(props.value) ? (props.value as Row[]) : [];
  const items = itemsOf(field.property);
  const columns = tableColumns(field.property);
  const others = Object.keys(items?.properties ?? {}).filter((name) => !columns.includes(name));
  const [shown, setShown] = useState(pageRows);
  const [open, setOpen] = useState<number | undefined>(undefined);
  const label = (name: string) => texts.settingLabel(connector.packageId, connector.serverType, `${field.key}/${name}`);
  const replace = (index: number, row: Row) => {
    props.onChange(rows.map((existing, at) => (at === index ? row : existing)));
  };
  const setCell = (index: number, name: string, value: unknown) => {
    const row = { ...rows[index] };
    if (value === undefined) {
      Reflect.deleteProperty(row, name);
    } else {
      row[name] = value;
    }
    replace(index, row);
  };
  const problemsOf = (index: number) =>
    Object.entries(props.errors)
      .filter(([pointer]) => pointer.startsWith(`/${field.key}/${index}/`) || pointer === `/${field.key}/${index}`)
      .map(([pointer, message]) => `${label(pointer.split('/').at(-1) ?? '')}: ${message}`);
  return (
    <div className="flex flex-col gap-2" id={props.id} data-testid={`settings-table-${field.key}`}>
      {rows.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.integrations.settings.noRows')}</p>
      ) : (
        <div className="overflow-auto">
          <table className="w-full text-sm">
            <thead>
              <tr>
                {columns.map((name) => (
                  <th key={name} scope="col" className="px-1 text-start font-medium">
                    {label(name)}
                    {items?.required?.includes(name) === true ? ' *' : ''}
                  </th>
                ))}
                <th scope="col" aria-label={t('config.integrations.settings.rowActions')} />
              </tr>
            </thead>
            <tbody>
              {rows.slice(0, shown).flatMap((row, index) => {
                const problems = problemsOf(index);
                const rest = Object.fromEntries(others.filter((name) => name in row).map((name) => [name, row[name]]));
                return [
                  <tr key={index}>
                    {columns.map((name) => (
                      <td key={name} className="p-1">
                        <Cell
                          label={t('config.integrations.settings.cell', { column: label(name), row: index + 1 })}
                          property={items?.properties?.[name] ?? {}}
                          value={row[name]}
                          onChange={(value) => {
                            setCell(index, name, value);
                          }}
                        />
                      </td>
                    ))}
                    <td className="p-1 text-end whitespace-nowrap">
                      {others.length === 0 ? null : (
                        <button
                          type="button"
                          className={buttonClass}
                          aria-expanded={open === index}
                          onClick={() => {
                            setOpen(open === index ? undefined : index);
                          }}
                        >
                          {t('config.integrations.settings.more')}
                        </button>
                      )}{' '}
                      <button
                        type="button"
                        className={buttonClass}
                        aria-label={t('config.integrations.settings.removeRow', { row: index + 1 })}
                        onClick={() => {
                          setOpen(undefined);
                          props.onInvalid(false);
                          props.onChange(rows.filter((_, at) => at !== index));
                        }}
                      >
                        {t('config.integrations.settings.remove')}
                      </button>
                    </td>
                  </tr>,
                  ...(open === index || problems.length > 0
                    ? [
                        <tr key={`${index}-more`}>
                          <td colSpan={columns.length + 1} className="p-1">
                            <FieldProblems messages={problems} />
                            {open === index ? (
                              <JsonField
                                label={t('config.integrations.settings.moreOf', { row: index + 1 })}
                                value={rest}
                                onInvalid={props.onInvalid}
                                onChange={(value) => {
                                  const kept = Object.fromEntries(
                                    Object.entries(row).filter(([name]) => !others.includes(name)),
                                  );
                                  replace(index, { ...kept, ...(value as Row | undefined) });
                                }}
                              />
                            ) : null}
                          </td>
                        </tr>,
                      ]
                    : []),
                ];
              })}
            </tbody>
          </table>
        </div>
      )}
      <div className="flex flex-wrap items-center gap-2">
        <button
          type="button"
          className={buttonClass}
          disabled={field.property.maxItems !== undefined && rows.length >= field.property.maxItems}
          onClick={() => {
            setShown(Math.max(shown, rows.length + 1));
            props.onChange([...rows, {}]);
          }}
        >
          {t('config.integrations.settings.addRow')}
        </button>
        {field.property['x-wp-ui']?.csv === true ? (
          <>
            <button type="button" className={buttonClass} onClick={() => file.current?.click()}>
              {t('config.integrations.settings.importCsv')}
            </button>
            <input
              ref={file}
              type="file"
              accept=".csv,text/csv"
              className="hidden"
              aria-label={t('config.integrations.settings.csvFile')}
              onChange={(event) => {
                const picked = event.target.files?.[0];
                event.target.value = '';
                void picked?.text().then((text) => {
                  props.onChange([...rows, ...rowsOfCsv(field.property, parseCsv(text))]);
                });
              }}
            />
            <span className="text-xs text-wp-text-muted">
              {t('config.integrations.settings.csvColumns', { columns: columns.join(', ') })}
            </span>
          </>
        ) : null}
        {rows.length > shown ? (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setShown(shown + pageRows * 4);
            }}
          >
            {t('config.integrations.settings.showMore', {
              shown: new Intl.NumberFormat(culture).format(shown),
              count: rows.length,
            })}
          </button>
        ) : null}
      </div>
    </div>
  );
}

/** What `SchemaForm` can draw of a field; the other widgets are drawn by the parts above. */
function formProperty(field: SettingsField, label: string, help: string | undefined): JSONSchemaProperty {
  const { property } = field;
  const type = property.type;
  return {
    type: type === 'integer' || type === 'number' || type === 'boolean' ? type : 'string',
    title: label,
    ...(help === undefined ? {} : { description: help }),
    'x-wp-ui': { advanced: field.advanced },
  };
}

/**
 * The settings of a connector (UIF §7.2): one `SchemaForm` per group of the schema's hints, with the advanced fields
 * behind their toggle, conditional fields, and parts for durations, lists and tables. `invalid` names the fields whose
 * text is not a value yet.
 */
export function SettingsForm(props: {
  connector: ConnectorRef;
  schema: ConnectorSettings;
  fields: readonly SettingsField[];
  values: SettingsValues;
  /** Messages by JSON pointer into the settings (`/host`). */
  errors: Readonly<Record<string, string>>;
  onChange(values: SettingsValues): void;
  onInvalid(invalid: readonly string[]): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const { connector, fields, values } = props;
  const invalid = useRef(new Set<string>());
  const setInvalid = (key: string, broken: boolean) => {
    if (invalid.current.has(key) !== broken) {
      if (broken) {
        invalid.current.add(key);
      } else {
        invalid.current.delete(key);
      }
      props.onInvalid([...invalid.current]);
    }
  };
  const shown = fields.filter((field) => isShown(field, values));
  // The groups come in the package's order; what it did not group follows.
  const groups = [...new Set([...(props.schema.settings['x-wp-ui']?.groups ?? []).map((group) => group.id), ''])];
  if (fields.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.integrations.settings.none')}</p>;
  }
  return (
    <div className="flex flex-col gap-3" data-testid="settings-form">
      {groups.map((group) => {
        const own = shown.filter((field) => field.group === group);
        if (own.length === 0) {
          return null;
        }
        const schema: JSONSchema = {
          type: 'object',
          properties: Object.fromEntries(
            own.map((field) => [
              field.key,
              formProperty(
                field,
                texts.settingLabel(connector.packageId, connector.serverType, field.key),
                texts.settingHelp(connector.packageId, connector.serverType, field.key),
              ),
            ]),
          ),
          required: own.filter((field) => field.required).map((field) => field.key),
        };
        const title = group === '' ? undefined : texts.groupLabel(connector.packageId, connector.serverType, group);
        return (
          <section key={group} {...(title === undefined ? {} : { 'aria-label': title })}>
            {title === undefined ? null : <h3 className="mb-1 font-medium">{title}</h3>}
            <SchemaForm
              schema={schema}
              values={values}
              fieldErrors={{ ...props.errors }}
              onChange={(next) => {
                props.onChange(
                  Object.fromEntries(Object.entries(next).filter(([, value]) => value !== '' && value !== undefined)),
                );
              }}
              renderWidget={({ key, id, value, onChange }) => {
                const field = own.find((candidate) => candidate.key === key);
                switch (field?.widget) {
                  case 'enum':
                    return <EnumSelect id={id} property={field.property} value={value} onChange={onChange} />;
                  case 'duration':
                    return (
                      <DurationField
                        id={id}
                        value={typeof value === 'string' ? value : undefined}
                        onChange={onChange}
                      />
                    );
                  case 'list':
                    return <ListField id={id} value={value} onChange={onChange} />;
                  case 'table':
                    return (
                      <TableField
                        id={id}
                        field={field}
                        connector={connector}
                        value={value}
                        errors={props.errors}
                        onChange={onChange}
                        onInvalid={(broken) => {
                          setInvalid(key, broken);
                        }}
                      />
                    );
                  case 'json':
                    return (
                      <JsonField
                        id={id}
                        value={value}
                        onChange={onChange}
                        onInvalid={(broken) => {
                          setInvalid(key, broken);
                        }}
                      />
                    );
                  default:
                    return undefined;
                }
              }}
            />
          </section>
        );
      })}
    </div>
  );
}

function SecretInput(props: {
  field: SecretField;
  label: string;
  isSet: boolean;
  value: string | undefined;
  error: string | undefined;
  onChange(value: string | undefined): void;
}) {
  const t = useT('app');
  const id = useId();
  const { field, isSet, value } = props;
  const long = field.kind === 'certificate' || field.kind === 'privateKey';
  const replacing = !isSet || value !== undefined;
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {props.label}
        {field.required ? ' *' : ''}
      </label>
      {!replacing ? (
        <div className="flex items-center gap-2">
          <span className="rounded border border-wp-border px-2 py-1 font-mono text-wp-text-muted">
            {t('form.secretSet')}
          </span>
          <button
            id={id}
            type="button"
            className={buttonClass}
            onClick={() => {
              props.onChange('');
            }}
          >
            {t('form.secretReplace')}
          </button>
        </div>
      ) : (
        <div className="flex items-start gap-2">
          {long ? (
            <textarea
              id={id}
              rows={4}
              dir="ltr"
              spellCheck={false}
              className={`${fieldClass} flex-1 font-mono`}
              value={value ?? ''}
              onChange={(event) => {
                props.onChange(event.target.value);
              }}
            />
          ) : (
            <input
              id={id}
              type="password"
              autoComplete="new-password"
              className={`${fieldClass} flex-1`}
              value={value ?? ''}
              onChange={(event) => {
                props.onChange(event.target.value);
              }}
            />
          )}
          {isSet ? (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                props.onChange(undefined);
              }}
            >
              {t('form.secretKeep')}
            </button>
          ) : null}
        </div>
      )}
      <FieldProblems messages={props.error === undefined ? [] : [props.error]} />
    </div>
  );
}

/**
 * The secrets of a connector (UIF §7.2): never shown, only "set"; replaced one by one. A family of secrets
 * (`community:<name>`) takes a name for each.
 */
export function SecretsForm(props: {
  connector: ConnectorRef;
  fields: readonly SecretField[];
  /** The secrets that are stored. */
  stored?: Readonly<Record<string, unknown>>;
  typed: Readonly<Record<string, string>>;
  /** Messages by JSON pointer (`/secrets/password`). */
  errors: Readonly<Record<string, string>>;
  onChange(typed: Record<string, string>): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const [names, setNames] = useState<Record<string, string>>({});
  const { connector, fields, typed } = props;
  const stored = props.stored ?? {};
  if (fields.length === 0) {
    return null;
  }
  const change = (id: string, value: string | undefined) => {
    const next = { ...typed };
    if (value === undefined) {
      Reflect.deleteProperty(next, id);
    } else {
      next[id] = value;
    }
    props.onChange(next);
  };
  const input = (field: SecretField, id: string, label: string) => (
    <SecretInput
      key={id}
      field={field}
      label={label}
      isSet={id in stored}
      value={typed[id]}
      error={props.errors[`/secrets/${id}`]}
      onChange={(value) => {
        change(id, value);
      }}
    />
  );
  return (
    <section
      aria-label={t('config.integrations.settings.secrets')}
      className="flex flex-col gap-3 rounded border border-wp-border p-4"
      data-testid="secrets-form"
    >
      <h3 className="font-medium">{t('config.integrations.settings.secrets')}</h3>
      {fields.map((field) => {
        const label = texts.secretLabel(connector.packageId, connector.serverType, field.id);
        if (field.pattern !== true) {
          return input(field, field.id, label);
        }
        const known = [...new Set([...Object.keys(stored), ...Object.keys(typed)])].filter((id) =>
          id.startsWith(`${field.id}:`),
        );
        const name = names[field.id] ?? '';
        const valid = /^[A-Za-z0-9._-]{1,64}$/.test(name) && !known.includes(`${field.id}:${name}`);
        return (
          <fieldset key={field.id} className="flex flex-col gap-2">
            <legend className="text-sm font-medium">{label}</legend>
            {known.map((id) =>
              input(
                field,
                id,
                t('config.integrations.settings.secretOf', { secret: label, name: id.slice(field.id.length + 1) }),
              ),
            )}
            <div className="flex items-end gap-2 text-sm">
              <label className="flex flex-col gap-1">
                {t('config.integrations.settings.secretName', { secret: label })}
                <input
                  className={fieldClass}
                  value={name}
                  onChange={(event) => {
                    setNames({ ...names, [field.id]: event.target.value });
                  }}
                />
              </label>
              <button
                type="button"
                className={buttonClass}
                disabled={!valid}
                onClick={() => {
                  change(`${field.id}:${name}`, '');
                  setNames({ ...names, [field.id]: '' });
                }}
              >
                {t('config.integrations.settings.addSecret')}
              </button>
            </div>
          </fieldset>
        );
      })}
    </section>
  );
}
