import { useT } from '@watchpoint/i18n';
import { ParameterField, type ParameterKind } from '@watchpoint/operation';
import { LocalizedNameInput } from '@watchpoint/ui';
import { useId } from 'react';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { useNameText } from '../registry/queries.ts';
import { Check, Choice, OwnProblems, TextField } from './fields.tsx';
import { emptyName, freeName, type TemplateParameter } from './reportTypes.ts';
import { Sortable } from './Sortable.tsx';

/** The kinds a person can choose when the report runs (RPT §8.4). */
const kinds: readonly ParameterKind[] = [
  'timeRange',
  'scope',
  'devices',
  'users',
  'userGroups',
  'priority',
  'text',
  'number',
  'boolean',
  'enum',
];

/** What is asked when the report runs. */
export function ParametersEditor(props: {
  parts: EditorParts;
  parameters: readonly TemplateParameter[];
  onChange: (parameters: TemplateParameter[]) => void;
}) {
  const t = useT('app');
  const nameText = useNameText();
  const id = useId();
  const { parts, parameters } = props;
  return (
    <div className="flex flex-col gap-2">
      <p className="text-xs text-wp-text-muted">{t('config.reports.parametersHelp')}</p>
      <Sortable
        testId="report-parameters-list"
        items={parameters}
        disabled={parts.readOnly}
        keyOf={(_, index) => String(index)}
        nameOf={(parameter) => nameText(parameter.label) || parameter.name}
        onChange={props.onChange}
      >
        {(parameter, index) => {
          const set = (patch: Partial<TemplateParameter>) => {
            props.onChange(parameters.map((p, at) => (at === index ? { ...p, ...patch } : p)));
          };
          return (
            <>
              <LocalizedNameInput
                label={t('config.reports.label')}
                value={parameter.label}
                onChange={(label) => {
                  set({ label: { translations: {}, ...label } });
                }}
              />
              <div className="flex flex-wrap items-end gap-3">
                <TextField
                  label={t('config.reports.parameterName')}
                  mono
                  value={parameter.name}
                  onChange={(name) => {
                    set({ name });
                  }}
                />
                <Choice
                  label={t('config.reports.parameterKind')}
                  value={parameter.kind}
                  options={kinds.map((kind) => ({ value: kind, text: t(`config.reports.kinds.${kind}`) }))}
                  onChange={(kind) => {
                    // The default is of the kind.
                    set({ kind: kind as ParameterKind, default: null, options: kind === 'enum' ? [] : null });
                  }}
                />
                <Check
                  label={t('config.reports.required')}
                  checked={parameter.required === true}
                  onChange={(required) => {
                    set({ required });
                  }}
                />
              </div>
              {parameter.kind === 'enum' ? (
                <TextField
                  label={t('config.reports.optionsLabel')}
                  mono
                  value={(parameter.options ?? []).join(', ')}
                  onChange={(value) => {
                    set({ options: value === '' ? [] : value.split(',').map((option) => option.trimStart()) });
                  }}
                />
              ) : null}
              <ParameterField
                key={parameter.kind}
                id={`${id}-${index}-default`}
                parameter={{
                  ...parameter,
                  label: { default: t('config.reports.default'), translations: {} },
                  required: false,
                }}
                value={parameter.default ?? undefined}
                dates={false}
                calendars={false}
                onChange={(value) => {
                  set({ default: value ?? null });
                }}
              />
              <OwnProblems parts={parts} path={`/parameters/${index}`} />
            </>
          );
        }}
      </Sortable>
      <Choice
        label={t('config.reports.addParameter')}
        value=""
        options={kinds.map((kind) => ({ value: kind, text: t(`config.reports.kinds.${kind}`) }))}
        onChange={(kind) => {
          const used = parameters.map((p) => p.name);
          const first =
            kind === 'timeRange'
              ? 'range'
              : kind === 'scope'
                ? 'locations'
                : ['devices', 'users', 'userGroups'].includes(kind)
                  ? kind
                  : `${kind}1`;
          const name = used.includes(first) ? freeName(first.replace(/\d+$/, ''), used) : first;
          props.onChange([
            ...parameters,
            { name, kind: kind as ParameterKind, label: emptyName(), ...(kind === 'enum' ? { options: [] } : {}) },
          ]);
        }}
      />
    </div>
  );
}
