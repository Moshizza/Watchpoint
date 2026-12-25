import type { ReactNode } from 'react';
import { StaleNote } from '../shared/StaleNote.tsx';
import type { KeptQuery } from '../shared/keptQuery.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useDownload } from './hooks.ts';
import type { ReportRun } from './model.ts';
import { useReportText } from './text.ts';

export const input =
  'px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm disabled:opacity-50 disabled:cursor-not-allowed';
export const button =
  'px-3 py-1 rounded border border-wp-border text-sm cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed';
export const primary =
  'px-3 py-1 rounded bg-wp-state-normal text-white text-sm cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed';

/** The three lists of the report pages, and the page under them. */
export function ReportsFrame(props: {
  active: 'templates' | 'runs' | 'schedules';
  title: string;
  children: ReactNode;
}) {
  const { t } = useReportText();
  const pages = [
    ['templates', '/reports'],
    ['runs', '/reports/runs'],
    ['schedules', '/reports/schedules'],
  ] as const;
  return (
    <section className="flex h-full flex-col gap-4 overflow-auto p-4" data-testid={`reports-${props.active}`}>
      <nav aria-label={t('reportPages.title')} className="flex gap-3 border-b border-wp-border">
        {pages.map(([id, path]) => (
          <TabLink
            key={id}
            to={path}
            className={`px-2 py-1 text-sm ${id === props.active ? 'border-b-2 border-wp-accent font-medium' : ''}`}
          >
            {t(`reportPages.${id}.title`)}
          </TabLink>
        ))}
      </nav>
      <h1 className="text-lg font-semibold">{props.title}</h1>
      {props.children}
    </section>
  );
}

/** What was read, or why there is nothing. */
export function Loaded<T>(props: { query: KeptQuery<T>; children: (data: T) => ReactNode }) {
  const { t, errorText } = useReportText();
  const { data, error, outdated } = props.query;
  if (error !== null) {
    return <Problem>{errorText(error)}</Problem>;
  }
  if (data === undefined) {
    return <p className="text-sm text-wp-text-muted">{t('reportPages.loading')}</p>;
  }
  return (
    <>
      {outdated ? <StaleNote /> : null}
      {props.children(data)}
    </>
  );
}

export function Problem(props: { children: ReactNode }) {
  return (
    <p role="alert" className="text-sm text-wp-state-alarm">
      {props.children}
    </p>
  );
}

/** The files of a report, or where it is. */
export function RunResult({ run }: { run: ReportRun }) {
  const { t, problem, errorText } = useReportText();
  const { download, error } = useDownload();
  if (run.status === 'failed') {
    return <Problem>{problem(run.errorCode ?? 'common.internal')}</Problem>;
  }
  if (run.status !== 'succeeded') {
    return (
      <span role="status" className="text-sm">
        {t(`reportPages.status.${run.status}`)}
      </span>
    );
  }
  return (
    <span className="flex flex-wrap items-center gap-2">
      {run.outputs.map((output) => (
        <button
          key={output.fileId}
          type="button"
          data-testid={`report-file-${output.format}`}
          title={output.name}
          aria-label={t('reportPages.download', { name: output.name })}
          className={button}
          onClick={() => void download(output)}
        >
          {t(`reportPages.format.${output.format}`)}
        </button>
      ))}
      {run.outputs.length === 0 ? <span className="text-sm">{t('reportPages.status.succeeded')}</span> : null}
      {error === undefined ? null : <Problem>{errorText(error)}</Problem>}
    </span>
  );
}
