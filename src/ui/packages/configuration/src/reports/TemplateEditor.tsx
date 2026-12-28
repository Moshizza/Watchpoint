import { useT } from '@watchpoint/i18n';
import {
  ParameterForm,
  ReportPreview,
  defaultsOf,
  givenParameters,
  useErrorText,
  useTabs,
} from '@watchpoint/operation';
import { useEffect, useId, useMemo, useState } from 'react';
import { useParams } from 'react-router';
import { EditorSection } from '../alarms/alarmFields.tsx';
import { member, setDocumentMember } from '../alarms/RuleSections.tsx';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { NameField } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { storedName } from '../shared/storedName.ts';
import { usePermission } from '../shared/usePermission.ts';
import { BlocksEditor, TemplateScopeContext } from './BlockEditor.tsx';
import { Choice, OptionalName, OwnProblems, TextField } from './fields.tsx';
import { ParametersEditor } from './ParametersEditor.tsx';
import { useDataSources, useLivePreview, useTemplateSummaries, useTemplateToCopy } from './queries.ts';
import {
  blockIds,
  copyTemplate,
  emptyName,
  newTemplate,
  templateObjectType,
  type ReportBlock,
  type TemplateDocument,
  type TemplateParameter,
} from './reportTypes.ts';

const none: never[] = [];

/** `/config/report-templates/:id` (RPT §8.5). `?new=1` creates, `&copy=<key>` from another template. */
export function TemplateEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const query = new URLSearchParams(currentPath.split('?')[1] ?? '');
  const isNew = query.get('new') === '1';
  const canEdit = usePermission('config.reports.edit').allowed;
  return (
    <ObjectEditor
      objectType={templateObjectType}
      id={id}
      title={t('config.reports.type')}
      isNew={isNew}
      readOnly={!canEdit}
    >
      {(parts) => <TemplateForm parts={parts} isNew={isNew} copy={query.get('copy') ?? undefined} />}
    </ObjectEditor>
  );
}

function TemplateForm(props: { parts: EditorParts; isNew: boolean; copy: string | undefined }) {
  const t = useT('app');
  const { parts, isNew, copy } = props;
  const sources = useDataSources();
  const original = useTemplateToCopy(isNew ? copy : undefined);
  const known = useTemplateSummaries();
  const empty = Object.keys(parts.value).length === 0;
  const start =
    !isNew || !empty
      ? undefined
      : copy === undefined
        ? newTemplate(t('config.reports.period'))
        : original.data === undefined || known.data === undefined
          ? undefined
          : copyTemplate(
              original.data.document,
              (name) => storedName(t('config.reports.copyName', { name })),
              known.data.map((k) => k.key),
            );
  useEffect(() => {
    if (start !== undefined) {
      parts.setValue(start as unknown as Record<string, unknown>);
    }
    // Only an empty new document is filled, once.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [start === undefined]);

  const parameters = member<TemplateParameter[]>(parts, 'parameters') ?? none;
  const blocks = member<ReportBlock[]>(parts, 'blocks') ?? none;
  const page = member<TemplateDocument['page']>(parts, 'page') ?? {};
  const [sample, setSample] = useState<Record<string, unknown>>({});
  const scope = useMemo(
    () => ({ parts, parameters, sample, sources: sources.data ?? none, ids: blockIds(blocks) }),
    [parts, parameters, sample, sources.data, blocks],
  );
  const failure = sources.error ?? original.error;
  if (failure !== null) {
    return <PageError error={failure} />;
  }
  return (
    <div className="grid gap-4 xl:grid-cols-2">
      <div className="flex min-w-0 flex-col gap-4">
        <NameField parts={parts} label={t('config.alarms.general.name')} />
        <TextField
          label={t('config.reports.key')}
          mono
          value={member<string>(parts, 'key') ?? ''}
          onChange={(key) => {
            setDocumentMember(parts, 'key', key);
          }}
        >
          <FieldProblems messages={parts.messagesAt('/key')} />
        </TextField>
        <OptionalName
          label={t('config.reports.description')}
          value={member(parts, 'description')}
          onChange={(description) => {
            setDocumentMember(parts, 'description', description);
          }}
        />
        <EditorSection title={t('config.reports.parameters')}>
          <ParametersEditor
            parts={parts}
            parameters={parameters}
            onChange={(next) => {
              setDocumentMember(parts, 'parameters', next);
            }}
          />
        </EditorSection>
        <EditorSection title={t('config.reports.content')}>
          <p className="text-xs text-wp-text-muted">
            {t('config.reports.placeholders')}{' '}
            <code dir="ltr">
              {[
                '{{site.name}}',
                '{{range.from}}',
                '{{range.to}}',
                '{{group}}',
                ...parameters.map((p) => `{{param.${p.name}}}`),
              ].join(' ')}
            </code>
          </p>
          <TemplateScopeContext value={scope}>
            <BlocksEditor
              blocks={blocks}
              path="/blocks"
              depth={1}
              onChange={(next) => {
                setDocumentMember(parts, 'blocks', next);
              }}
            />
          </TemplateScopeContext>
          <FieldProblems messages={parts.messagesAt('/blocks')} />
        </EditorSection>
        <EditorSection title={t('config.reports.page')}>
          <div className="flex flex-wrap items-end gap-3">
            <Choice
              label={t('config.reports.paper')}
              value={page.size ?? 'a4'}
              options={['a4', 'letter'].map((size) => ({ value: size, text: t(`config.reports.papers.${size}`) }))}
              onChange={(size) => {
                setDocumentMember(parts, 'page', { ...page, size });
              }}
            />
            <Choice
              label={t('config.reports.orientation')}
              value={page.orientation ?? 'portrait'}
              options={['portrait', 'landscape'].map((o) => ({
                value: o,
                text: t(`config.reports.orientations.${o}`),
              }))}
              onChange={(orientation) => {
                setDocumentMember(parts, 'page', { ...page, orientation });
              }}
            />
          </div>
          <OptionalName
            label={t('config.reports.footer')}
            value={page.footer}
            onChange={(footer) => {
              setDocumentMember(parts, 'page', { ...page, footer: footer ?? null });
            }}
          />
          <OwnProblems parts={parts} path="/page" />
        </EditorSection>
      </div>
      <TemplatePreview parts={parts} parameters={parameters} sample={sample} onSample={setSample} />
    </div>
  );
}

/** What the template makes with the rights of who edits it, in the frame of the reports (RPT §8.4). */
function TemplatePreview(props: {
  parts: EditorParts;
  parameters: readonly TemplateParameter[];
  sample: Record<string, unknown>;
  onSample: (sample: Record<string, unknown>) => void;
}) {
  const t = useT('app');
  const headingId = useId();
  const errorText = useErrorText();
  const canRun = usePermission('reports.run');
  const document = props.parts.value as unknown as TemplateDocument;
  const template = {
    id: null,
    key: '',
    name: emptyName(),
    description: null,
    standard: false,
    parameters: [...props.parameters],
  };
  // What was chosen for the preview, else the default.
  const chosen = { ...defaultsOf(template), ...props.sample };
  const parameters = Object.fromEntries(
    Object.entries(givenParameters(chosen)).filter(([name]) => props.parameters.some((p) => p.name === name)),
  );
  const ready = canRun.allowed && (document.blocks?.length ?? 0) > 0;
  const { html, error, making } = useLivePreview(ready ? { document, parameters } : undefined);
  return (
    <aside
      aria-labelledby={headingId}
      className="flex min-w-0 flex-col gap-2 xl:sticky xl:top-0 xl:h-[calc(100vh-9rem)] xl:overflow-auto"
      data-testid="template-preview"
    >
      <h3 id={headingId} className="text-sm font-semibold">
        {t('reportPages.preview.show')}
      </h3>
      {canRun.ready && !canRun.allowed ? (
        <p className="text-sm text-wp-text-muted">{t('config.reports.noPreview')}</p>
      ) : (
        <>
          <ParameterForm template={template} value={chosen} dates onChange={props.onSample} />
          <p role="status" className="min-h-5 text-xs text-wp-text-muted">
            {!ready ? t('config.reports.emptyPreview') : making ? t('config.reports.making') : ''}
          </p>
          {error === null || making ? null : (
            <p className="text-sm text-wp-text-muted" data-testid="preview-problem">
              {errorText(error).title}
            </p>
          )}
          {html === undefined ? null : <ReportPreview html={html} />}
        </>
      )}
    </aside>
  );
}
