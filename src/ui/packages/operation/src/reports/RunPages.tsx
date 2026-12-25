import { useParams } from 'react-router';
import { TabLink } from '../shell/TabLink.tsx';
import { useRun, useRuns, useTemplates } from './hooks.ts';
import type { ReportRun } from './model.ts';
import { button, Loaded, ReportsFrame, RunResult } from './parts.tsx';
import { useReportText } from './text.ts';

/** The name of a report by its key; the key when it is not offered (any more). */
export function useTemplateName(): (key: string) => string {
  const { name } = useReportText();
  const templates = useTemplates().data?.items ?? [];
  return (key) => {
    const template = templates.find((item) => item.key === key);
    return template === undefined ? key : name(template.name);
  };
}

/** Reports that were asked for or made by a schedule. */
export function RunTable(props: { runs: readonly ReportRun[]; readerName?: (id: string) => string }) {
  const { t, time } = useReportText();
  const templateName = useTemplateName();
  return (
    <table className="w-full text-start text-sm" data-testid="report-runs">
      <thead>
        <tr className="border-b border-wp-border text-xs">
          <th className="p-1 text-start">{t('reportPages.runs.time')}</th>
          <th className="p-1 text-start">
            {props.readerName === undefined ? t('reportPages.runs.report') : t('reportPages.runs.reader')}
          </th>
          <th className="p-1 text-start">{t('reportPages.runs.result')}</th>
        </tr>
      </thead>
      <tbody>
        {props.runs.map((run) => (
          <tr key={run.id} className="border-b border-wp-border align-top" data-testid="report-run">
            <td className="p-1">{time(run.scheduledAt ?? run.queuedAt)}</td>
            <td className="p-1">
              {props.readerName === undefined ? (
                <TabLink to={`/reports/runs/${run.id}`} className="underline">
                  {templateName(run.template)}
                </TabLink>
              ) : (
                props.readerName(run.reader)
              )}
            </td>
            <td className="p-1">
              <RunResult run={run} />
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

/** `/reports/runs`: the caller's reports, asked for or made by a schedule. */
export function RunsPage() {
  const { t } = useReportText();
  const runs = useRuns();
  return (
    <ReportsFrame active="runs" title={t('reportPages.runs.title')}>
      <p className="text-sm text-wp-text-muted">{t('reportPages.runs.kept')}</p>
      <Loaded query={runs}>
        {(data) => {
          const items = data.pages.flatMap((page) => page.items);
          return items.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('reportPages.runs.none')}</p>
          ) : (
            <RunTable runs={items} />
          );
        }}
      </Loaded>
      {runs.hasNextPage ? (
        <button
          type="button"
          className={`${button} self-start`}
          disabled={runs.isFetchingNextPage}
          onClick={() => void runs.fetchNextPage()}
        >
          {t('reportPages.more')}
        </button>
      ) : null}
    </ReportsFrame>
  );
}

/** `/reports/runs/:id`: one report with its files, where the link of a message leads. */
export function RunPage() {
  const { id = '' } = useParams();
  const { t, time } = useReportText();
  const templateName = useTemplateName();
  const run = useRun(id);
  return (
    <ReportsFrame
      active="runs"
      title={run.data === undefined ? t('reportPages.runs.title') : templateName(run.data.template)}
    >
      <Loaded query={run}>
        {(data) => (
          <div className="flex flex-col gap-3" data-testid="report-run-page">
            <p className="text-sm">{time(data.scheduledAt ?? data.queuedAt)}</p>
            <RunResult run={data} />
          </div>
        )}
      </Loaded>
    </ReportsFrame>
  );
}
