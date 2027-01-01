import { Button, Loading, Message } from '@watchpoint/ui';
import type { ReactNode } from 'react';
import { StaleNote } from '../shared/StaleNote.tsx';
import type { KeptQuery } from '../shared/keptQuery.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useDownload } from './hooks.ts';
import type { ReportRun } from './model.ts';
import { useReportText } from './text.ts';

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
      <nav aria-label={t('reportPages.title')} className="flex gap-1 border-b border-wp-border">
        {pages.map(([id, path]) => (
          <TabLink
            key={id}
            to={path}
            aria-current={id === props.active ? 'page' : undefined}
            className={`min-h-10 content-center border-b-2 px-3 text-sm font-semibold ${id === props.active ? 'border-wp-accent' : 'border-transparent text-wp-text-muted hover:text-wp-text'}`}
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
    return <Loading label={t('reportPages.loading')} />;
  }
  return (
    <>
      {outdated ? <StaleNote /> : null}
      {props.children(data)}
    </>
  );
}

export function Problem(props: { children: ReactNode }) {
  return <Message tone="error">{props.children}</Message>;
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
        <Button
          key={output.fileId}
          data-testid={`report-file-${output.format}`}
          title={output.name}
          aria-label={t('reportPages.download', { name: output.name })}
          onClick={() => void download(output)}
        >
          {t(`reportPages.format.${output.format}`)}
        </Button>
      ))}
      {run.outputs.length === 0 ? <span className="text-sm">{t('reportPages.status.succeeded')}</span> : null}
      {error === undefined ? null : <Problem>{errorText(error)}</Problem>}
    </span>
  );
}
