import { useMemo, useState } from 'react';
import { useParams } from 'react-router';
import { usePermissions } from '../permissions/permissions.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { FormatChoice } from './FormatChoice.tsx';
import { useMakeReport, usePreview, useRun, useTemplate, useTemplates } from './hooks.ts';
import {
  defaultsOf,
  givenParameters,
  missingParameters,
  type Parameters,
  type ReportFormat,
  type ReportTemplate,
} from './model.ts';
import { ParameterForm } from './ParameterForm.tsx';
import { button, Loaded, primary, Problem, ReportsFrame, RunResult } from './parts.tsx';
import { reportPermissions } from './permissions.ts';
import { useReportText } from './text.ts';

/** `/reports`: the reports the caller can run. */
export function TemplatesPage() {
  const { t, name } = useReportText();
  const templates = useTemplates();
  return (
    <ReportsFrame active="templates" title={t('reportPages.templates.title')}>
      <Loaded query={templates}>
        {({ items }) =>
          items.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('reportPages.templates.none')}</p>
          ) : (
            <ul className="grid gap-3 md:grid-cols-2 xl:grid-cols-3">
              {items.map((template) => (
                <li key={template.key} className="rounded border border-wp-border p-3">
                  <TabLink
                    to={`/reports/templates/${encodeURIComponent(template.key)}`}
                    className="font-medium underline"
                  >
                    {name(template.name)}
                  </TabLink>
                  {template.description === null || template.description === undefined ? null : (
                    <p className="mt-1 text-sm text-wp-text-muted">{name(template.description)}</p>
                  )}
                </li>
              ))}
            </ul>
          )
        }
      </Loaded>
    </ReportsFrame>
  );
}

/** `/reports/templates/:key`: chooses the parameters, shows a preview and makes the files. */
export function TemplatePage() {
  const { key = '' } = useParams();
  const { t, name } = useReportText();
  const template = useTemplate(key);
  return (
    <ReportsFrame
      active="templates"
      title={template.data === undefined ? t('reportPages.templates.title') : name(template.data.name)}
    >
      <Loaded query={template}>{(data) => <ReportForm key={data.key} template={data} />}</Loaded>
    </ReportsFrame>
  );
}

function ReportForm({ template }: { template: ReportTemplate }) {
  const { t, name, errorText, problem } = useReportText();
  const permissions = usePermissions();
  const [parameters, setParameters] = useState<Parameters>(() => defaultsOf(template));
  const [formats, setFormats] = useState<ReportFormat[]>(['html']);
  const preview = usePreview();
  const { start, job } = useMakeReport();
  const missing = missingParameters(template, parameters);
  const request = { template: template.key, parameters: givenParameters(parameters) };
  const making = start.isPending || job?.status === 'running';
  return (
    <>
      {template.description == null ? null : <p className="text-sm text-wp-text-muted">{name(template.description)}</p>}
      <ParameterForm template={template} value={parameters} dates onChange={setParameters} />
      <FormatChoice value={formats} onChange={setFormats} />
      {missing.length === 0 ? null : (
        <p className="text-sm text-wp-text-muted">
          {t('reportPages.missing', {
            names: template.parameters
              .filter((p) => missing.includes(p.name))
              .map((p) => name(p.label))
              .join(', '),
          })}
        </p>
      )}
      <div className="flex flex-wrap items-center gap-2">
        <button
          type="button"
          className={button}
          disabled={missing.length > 0 || preview.isPending}
          onClick={() => preview.mutate({ body: request })}
        >
          {t('reportPages.preview.show')}
        </button>
        <button
          type="button"
          className={primary}
          disabled={missing.length > 0 || formats.length === 0 || making}
          onClick={() => start.mutate({ body: { ...request, formats } })}
        >
          {t('reportPages.make')}
        </button>
        {permissions.has(reportPermissions.schedule) ? (
          <TabLink to={`/reports/schedules/new/${encodeURIComponent(template.key)}`} className="text-sm underline">
            {t('reportPages.schedules.add')}
          </TabLink>
        ) : null}
        {making ? (
          <span role="status" className="text-sm">
            {t('reportPages.making', { progress: job?.progress ?? 0 })}
          </span>
        ) : null}
      </div>
      {start.error ? <Problem>{errorText(start.error)}</Problem> : null}
      {job?.status === 'failed' ? (
        <Problem>{problem(job.error?.code ?? 'common.internal', job.error?.args)}</Problem>
      ) : null}
      {job?.status === 'succeeded' && job.result != null ? <MadeReport run={job.result.run} /> : null}
      {preview.isPending ? (
        <span role="status" className="text-sm">
          {t('reportPages.loading')}
        </span>
      ) : null}
      {preview.error ? <Problem>{errorText(preview.error)}</Problem> : null}
      {preview.data === undefined ? null : <ReportPreview html={preview.data.html} />}
    </>
  );
}

function MadeReport({ run }: { run: string }) {
  const { t } = useReportText();
  return (
    <div className="flex flex-wrap items-center gap-2" data-testid="report-made">
      <span className="text-sm">{t('reportPages.made')}</span>
      <Loaded query={useRun(run)}>{(data) => <RunResult run={data} />}</Loaded>
    </div>
  );
}

/** The document in a frame of its own that runs nothing, opens nothing and reaches nothing of the application (RPT §8.4). */
export function ReportPreview({ html }: { html: string }) {
  const { t } = useReportText();
  // The frame is loaded once for a document, not at each change of the form.
  const frame = useMemo(
    () => (
      <iframe
        title={t('reportPages.preview.title')}
        sandbox=""
        referrerPolicy="no-referrer"
        srcDoc={html}
        className="min-h-[32rem] w-full min-w-[56rem] flex-1 rounded border border-wp-border bg-white"
      />
    ),
    [html, t],
  );
  return (
    <>
      <p className="text-xs text-wp-text-muted">{t('reportPages.preview.note')}</p>
      {/* As wide as a page: in a narrow frame the columns of the tables would be broken into letters. */}
      <div className="flex min-h-[32rem] flex-1 overflow-x-auto">{frame}</div>
    </>
  );
}
