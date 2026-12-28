import { formatDuration, useCulture, useT } from '@watchpoint/i18n';
import { localize } from '@watchpoint/model';
import { useId, useState } from 'react';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { useErrorText } from '../shared/errors.ts';
import { useSiteTime } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { shownStatus, useAutomations, useLiveRuns, useReason, useRuns } from './hooks.ts';
import {
  between,
  endedStatuses,
  openStatuses,
  type AutomationInfo,
  type AutomationRun,
  type RunStatus,
  type StartParameter,
} from './model.ts';
import { StartAutomation } from './StartAutomation.tsx';
import { TasksInbox } from './Tasks.tsx';

const field = 'rounded border border-wp-border bg-wp-bg px-2 py-1 text-sm';

const colours: Partial<Record<RunStatus, string>> = {
  running: 'bg-wp-state-normal-bg text-wp-state-normal-fg',
  held: 'bg-wp-state-maintenance-bg text-wp-state-maintenance-fg',
  failed: 'bg-wp-state-alarm-bg text-wp-state-alarm-fg',
  timedOut: 'bg-wp-state-alarm-bg text-wp-state-alarm-fg',
};

export function RunStatusBadge({ status }: { status: RunStatus }) {
  const t = useT('app');
  return (
    <span className={`rounded px-2 py-0.5 text-xs ${colours[status] ?? 'bg-wp-surface-raised'}`}>
      {t(`automations.status.${status}`)}
    </span>
  );
}

/** What was typed, as the type wants it; undefined: nothing, or something else. */
function valueOf(type: string, text: string): unknown {
  switch (type) {
    case 'bool':
      return text === '' ? undefined : text === 'true';
    case 'int':
      return /^\s*-?\d+\s*$/.test(text) && Number.isSafeInteger(Number(text)) ? Number(text) : undefined;
    case 'decimal':
      return text.trim() !== '' && Number.isFinite(Number(text)) ? Number(text) : undefined;
    default:
      return text === '' ? undefined : text;
  }
}

function ParameterField(props: { parameter: StartParameter; value: string; onChange(value: string): void }) {
  const t = useT('app');
  const id = useId();
  const { parameter, value, onChange } = props;
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm">
        {parameter.name}
        {parameter.required ? ' *' : ''}
      </label>
      {parameter.type === 'bool' ? (
        <select
          id={id}
          className={field}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        >
          <option value="">{t('automations.start.notSet')}</option>
          <option value="true">{t('automations.tasks.yes')}</option>
          <option value="false">{t('automations.tasks.no')}</option>
        </select>
      ) : (
        <input
          id={id}
          dir="auto"
          className={field}
          maxLength={1000}
          {...(parameter.type === 'string'
            ? {}
            : { type: 'number', step: parameter.type === 'int' ? 1 : 'any', dir: 'ltr' })}
          value={value}
          onChange={(event) => {
            onChange(event.target.value);
          }}
        />
      )}
    </div>
  );
}

/** One automation that a person starts: what it asks for, then the start. Closing it and opening it again is another start. */
function StartCard({ automation }: { automation: AutomationInfo }) {
  const t = useT('app');
  const { culture } = useCulture();
  const [open, setOpen] = useState(false);
  const [typed, setTyped] = useState<Readonly<Record<string, string>>>({});
  const parameters = automation.parameters ?? [];
  const given = parameters.map((p) => ({ p, text: typed[p.name] ?? '', value: valueOf(p.type, typed[p.name] ?? '') }));
  const name = localize(automation.name, culture);
  return (
    <li className="flex flex-col gap-2 rounded border border-wp-border p-2" data-testid="automation-start">
      <div className="flex items-center justify-between gap-2">
        <span className="text-sm font-medium">{name}</span>
        <button
          type="button"
          aria-expanded={open}
          aria-label={t(open ? 'automations.start.close' : 'automations.start.open', { name })}
          className="rounded border border-wp-border px-2 py-1 text-sm"
          onClick={() => {
            setOpen(!open);
            setTyped({});
          }}
        >
          {t(open ? 'automations.start.closeShort' : 'automations.start.openShort')}
        </button>
      </div>
      {open ? (
        <div className="flex flex-col gap-2 text-sm">
          {parameters.map((parameter) => (
            <ParameterField
              key={parameter.name}
              parameter={parameter}
              value={typed[parameter.name] ?? ''}
              onChange={(value) => {
                setTyped({ ...typed, [parameter.name]: value });
              }}
            />
          ))}
          <StartAutomation
            automation={automation}
            parameters={Object.fromEntries(
              given.flatMap(({ p, value }) => (value === undefined ? [] : [[p.name, value]])),
            )}
            disabled={given.some(({ p, text, value }) => value === undefined && (p.required || text !== ''))}
          />
        </div>
      ) : null}
    </li>
  );
}

function StartByHand({ automations }: { automations: readonly AutomationInfo[] }) {
  const t = useT('app');
  const title = useId();
  const mine = automations.filter((automation) => automation.mayStart);
  return mine.length === 0 ? null : (
    <section aria-labelledby={title} className="flex flex-col gap-2">
      <h2 id={title} className="font-semibold">
        {t('automations.start.title')}
      </h2>
      <ul className="grid gap-2 md:grid-cols-2 xl:grid-cols-3">
        {mine.map((automation) => (
          <StartCard key={automation.id} automation={automation} />
        ))}
      </ul>
    </section>
  );
}

const hour = 3_600_000;
const periods = { hour, day: 24 * hour, week: 7 * 24 * hour };

/** Why it stands as it does, in a few words. */
function Remark({ run, status }: { run: AutomationRun; status: RunStatus }) {
  const t = useT('app');
  const reason = useReason();
  const parts = [
    ...(run.count > 1 ? [t('automations.runs.times', { count: run.count })] : []),
    ...(status === 'held' && run.heldByName !== null ? [t('automations.runs.heldBy', { name: run.heldByName })] : []),
    ...(status === 'held' && run.inMaintenance ? [t('automations.runs.maintenance')] : []),
    ...(run.cancelledByName === null ? [] : [t('automations.runs.cancelledBy', { name: run.cancelledByName })]),
    ...(run.error === null || (status === 'cancelled' && run.cancelledByName !== null) ? [] : [reason(run.error)]),
    ...(run.message === null ? [] : [run.message]),
  ];
  return <span dir="auto">{parts.join(' · ')}</span>;
}

function Runs({ automations }: { automations: readonly AutomationInfo[] | undefined }) {
  const t = useT('app');
  const { culture } = useCulture();
  const time = useSiteTime();
  const errorText = useErrorText();
  const stale = useLiveStale();
  const [title, automationId, statusId, periodId] = [useId(), useId(), useId(), useId()];
  const [automation, setAutomation] = useState('');
  const [status, setStatus] = useState('');
  // The beginning of a period is taken when it is chosen, else every read would be another list.
  const [period, setPeriod] = useState<{ name: string; from?: string }>({ name: '' });
  const live = useLiveRuns();
  const list = useRuns(
    {
      ...(automation === '' ? {} : { automation }),
      ...(status === '' ? {} : { status: status === 'open' ? openStatuses.join(',') : status }),
      ...(period.from === undefined ? {} : { from: period.from }),
    },
    live,
  );
  const names = [...(automations ?? [])].sort((a, b) =>
    localize(a.name, culture).localeCompare(localize(b.name, culture), culture),
  );
  return (
    <section aria-labelledby={title} className="flex flex-col gap-2">
      <h2 id={title} className="font-semibold">
        {t('automations.runs.title')}
      </h2>
      <div className="flex flex-wrap items-end gap-3">
        <div className="flex flex-col gap-1">
          <label htmlFor={automationId} className="text-xs">
            {t('automations.runs.automation')}
          </label>
          <select
            id={automationId}
            className={field}
            value={automation}
            onChange={(event) => {
              setAutomation(event.target.value);
            }}
          >
            <option value="">{t('automations.runs.anyAutomation')}</option>
            {names.map((one) => (
              <option key={one.id} value={one.id}>
                {localize(one.name, culture)}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={statusId} className="text-xs">
            {t('automations.runs.status')}
          </label>
          <select
            id={statusId}
            className={field}
            value={status}
            onChange={(event) => {
              setStatus(event.target.value);
            }}
          >
            <option value="">{t('automations.runs.anyStatus')}</option>
            <option value="open">{t('automations.runs.open')}</option>
            {[...openStatuses, ...endedStatuses].map((one) => (
              <option key={one} value={one}>
                {t(`automations.status.${one}`)}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={periodId} className="text-xs">
            {t('automations.runs.period')}
          </label>
          <select
            id={periodId}
            className={field}
            value={period.name}
            onChange={(event) => {
              const name = event.target.value;
              const length = periods[name as keyof typeof periods] as number | undefined;
              setPeriod(
                length === undefined
                  ? { name: '' }
                  : { name, from: new Date(new Date().getTime() - length).toISOString() },
              );
            }}
          >
            <option value="">{t('automations.runs.anyTime')}</option>
            {Object.keys(periods).map((one) => (
              <option key={one} value={one}>
                {t(`automations.runs.last.${one}`)}
              </option>
            ))}
          </select>
        </div>
      </div>
      {stale || list.outdated ? <StaleNote /> : null}
      {list.error === null ? null : <p role="alert">{errorText(list.error).title}</p>}
      <div className="overflow-x-auto">
        <table className="w-full text-sm">
          <thead>
            <tr>
              {['requested', 'automation', 'status', 'startedBy', 'took', 'remark'].map((column) => (
                <th key={column} scope="col" className="pe-3 text-start font-medium">
                  {t(`automations.runs.columns.${column}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {list.runs?.map((run) => {
              const now = shownStatus(run, live);
              return (
                <tr key={run.id} data-testid="automation-run" className="border-t border-wp-border align-top">
                  <td className="whitespace-nowrap py-1 pe-3">
                    <time dateTime={run.requestedAt}>{time(run.requestedAt)}</time>
                  </td>
                  <td className="py-1 pe-3">
                    <TabLink to={`/automations/runs/${run.id}`} className="underline">
                      {localize(run.automationName, culture)}
                    </TabLink>
                  </td>
                  <td className="py-1 pe-3">
                    <RunStatusBadge status={now} />
                  </td>
                  <td className="py-1 pe-3">
                    {run.startedByName ??
                      (run.trigger === null ? '' : t(`config.automations.trigger.kinds.${run.trigger}`))}
                  </td>
                  <td className="whitespace-nowrap py-1 pe-3">
                    {run.startedAt === null || run.finishedAt === null
                      ? ''
                      : formatDuration(between(run.startedAt, run.finishedAt), culture)}
                  </td>
                  <td className="py-1">
                    <Remark run={run} status={now} />
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      {list.runs?.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('automations.runs.none')}</p>
      ) : list.hasNextPage ? (
        <button
          type="button"
          className="self-start rounded border border-wp-border px-2 py-1 text-sm disabled:opacity-50"
          disabled={list.isFetchingNextPage}
          onClick={() => void list.fetchNextPage()}
        >
          {t('automations.runs.more')}
        </button>
      ) : null}
    </section>
  );
}

function Shown({ answers }: { answers: boolean }) {
  const errorText = useErrorText();
  const automations = useAutomations();
  return (
    <>
      {answers ? <TasksInbox /> : null}
      {automations.error === null ? null : <p role="alert">{errorText(automations.error).title}</p>}
      <StartByHand automations={automations.data ?? []} />
      <Runs automations={automations.data} />
    </>
  );
}

/** `/automations`: the questions for this person, the starts by hand and the runs (spec AUT §10). */
export function AutomationsPage() {
  const t = useT('app');
  const permissions = usePermissions();
  const views = permissions.has(operationPermissions.automationsView);
  const answers = permissions.has(operationPermissions.automationsAnswer);
  return (
    <div className="flex h-full flex-col gap-6 overflow-auto p-4" data-testid="automations-page">
      <h1 className="text-lg font-semibold">{t('navigator.automations')}</h1>
      {views ? <Shown answers={answers} /> : answers ? <TasksInbox /> : null}
      {permissions.ready && !views && !answers ? <p role="status">{t('automations.notAllowed')}</p> : null}
    </div>
  );
}
