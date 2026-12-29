import { formatDuration, useCulture, useT } from '@watchpoint/i18n';
import { localize } from '@watchpoint/model';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState, type ReactNode } from 'react';
import { useParams } from 'react-router';
import { AttachedFiles } from '../alarms/files.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useDeviceNames } from '../shared/queries.ts';
import { useSiteTime } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { TabLink } from '../shell/TabLink.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { RunStatusBadge } from './AutomationsPage.tsx';
import { shownStatus, useAutomations, useLiveRuns, useReason, useRun, useRunControl } from './hooks.ts';
import { between, isOpen, type AutomationRun, type RunDetail, type RunStatus, type RunStep } from './model.ts';

const button = 'rounded border border-wp-border px-3 py-1 text-sm disabled:opacity-50';

/** Pause, go on and end, for who may (`automations.control` on the whole place of the automation). */
function Controls({ run, status }: { run: AutomationRun; status: RunStatus }) {
  const t = useT('app');
  const errorText = useErrorText();
  const [asking, setAsking] = useState(false);
  const pause = useRunControl('pause');
  const resume = useRunControl('resume');
  const cancel = useRunControl('cancel');
  const params = { path: { id: run.id } };
  const busy = pause.isPending || resume.isPending || cancel.isPending;
  // The last one that was pressed says how it went.
  const error = [pause, resume, cancel].sort((a, b) => b.submittedAt - a.submittedAt)[0]?.error ?? null;
  return (
    <div className="flex flex-wrap items-center gap-2">
      {status === 'running' || (status === 'held' && run.heldBy === null) ? (
        <button
          type="button"
          className={button}
          disabled={busy}
          onClick={() => {
            pause.mutate({ params });
          }}
        >
          {t('automations.run.pause')}
        </button>
      ) : null}
      {status === 'held' && run.heldBy !== null ? (
        <button
          type="button"
          className={button}
          disabled={busy}
          onClick={() => {
            resume.mutate({ params });
          }}
        >
          {t('automations.run.resume')}
        </button>
      ) : null}
      <button
        type="button"
        className={button}
        disabled={busy}
        onClick={() => {
          setAsking(true);
        }}
      >
        {t('automations.run.cancel')}
      </button>
      {error === null ? null : (
        <p role="alert" className="text-sm text-wp-state-alarm-fg">
          {errorText(error).title}
        </p>
      )}
      <ConfirmDialog
        open={asking}
        onOpenChange={setAsking}
        title={t('automations.run.cancelTitle')}
        description={t('automations.run.cancelText')}
        confirmLabel={t('automations.run.cancel')}
        isDestructive
        onConfirm={() => {
          setAsking(false);
          cancel.mutate({ params });
        }}
      />
    </div>
  );
}

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex gap-2">
      <dt className="w-40 shrink-0 text-wp-text-muted">{label}</dt>
      <dd className="min-w-0 break-words" dir="auto">
        {children}
      </dd>
    </div>
  );
}

function Facts({ run, status }: { run: AutomationRun; status: RunStatus }) {
  const t = useT('app');
  const time = useSiteTime();
  const reason = useReason();
  const names = useDeviceNames(run.deviceId === null ? [] : [run.deviceId]);
  const fact = (key: string) => t(`automations.run.facts.${key}`);
  return (
    <dl className="flex flex-col gap-1 text-sm">
      <Fact label={fact('startedBy')}>
        {run.startedByName ?? (run.trigger === null ? '' : t(`config.automations.trigger.kinds.${run.trigger}`))}
      </Fact>
      {run.deviceId === null ? null : (
        <Fact label={t('automations.device')}>
          <TabLink to={`/devices/${run.deviceId}`} className="underline">
            {names(run.deviceId) ?? t('automations.device')}
          </TabLink>
        </Fact>
      )}
      {run.alarmId === null ? null : (
        <Fact label={t('automations.alarm')}>
          <TabLink to={`/alarms/${run.alarmId}`} className="underline">
            {t('automations.run.openAlarm')}
          </TabLink>
        </Fact>
      )}
      {run.callerRun === null ? null : (
        <Fact label={fact('caller')}>
          <TabLink to={`/automations/runs/${run.callerRun}`} className="underline">
            {t('automations.run.openCaller')}
          </TabLink>
        </Fact>
      )}
      <Fact label={fact('requestedAt')}>{time(run.requestedAt)}</Fact>
      {run.startedAt === null ? null : <Fact label={fact('startedAt')}>{time(run.startedAt)}</Fact>}
      {run.finishedAt === null ? null : <Fact label={fact('finishedAt')}>{time(run.finishedAt)}</Fact>}
      {status === 'held' ? (
        <Fact label={fact('held')}>
          {[
            time(run.heldAt),
            ...(run.heldByName === null ? [] : [t('automations.runs.heldBy', { name: run.heldByName })]),
            ...(run.inMaintenance ? [t('automations.runs.maintenance')] : []),
          ].join(' · ')}
        </Fact>
      ) : null}
      {run.cancelledByName === null ? null : <Fact label={fact('cancelledBy')}>{run.cancelledByName}</Fact>}
      {run.error === null ? null : <Fact label={fact('error')}>{reason(run.error)}</Fact>}
      {run.message === null && !run.messageLeftOut ? null : (
        <Fact label={fact('message')}>{run.message ?? t('automations.run.messageLeftOut')}</Fact>
      )}
    </dl>
  );
}

/** What a step did: how it ended, its way, how many devices. */
function StepLine({ step, over }: { step: RunStep; over: boolean }) {
  const t = useT('app');
  const { culture } = useCulture();
  const time = useSiteTime();
  const reason = useReason();
  // A run that somebody ended leaves that code on the step where it was; the step itself did nothing wrong.
  const stopped = step.error === 'aut.run.cancelled';
  const outcome = stopped
    ? 'unfinished'
    : step.error !== null
      ? 'failed'
      : step.completedAt !== null
        ? 'done'
        : over
          ? 'unfinished'
          : 'underWay';
  const counts = (step.succeeded ?? 0) + (step.failed ?? 0);
  return (
    <li data-testid="run-step" className="flex flex-col gap-0.5 border-s-2 border-wp-border ps-3">
      <div className="flex flex-wrap items-baseline gap-x-3">
        <span className="font-mono" dir="ltr">
          {step.step}
        </span>
        <span className={outcome === 'failed' ? 'text-wp-state-alarm-fg' : 'text-wp-text-muted'}>
          {t(`automations.run.outcomes.${outcome}`)}
        </span>
        {step.branch === null ? null : <span>{t('automations.run.way', { way: step.branch })}</span>}
        <time className="text-xs text-wp-text-muted" dateTime={step.startedAt}>
          {time(step.startedAt)}
        </time>
        {step.completedAt === null ? null : (
          <span className="text-xs text-wp-text-muted">
            {formatDuration(between(step.startedAt, step.completedAt), culture)}
          </span>
        )}
      </div>
      {counts === 0 ? null : (
        <span>{t('automations.run.devices', { succeeded: step.succeeded ?? 0, failed: step.failed ?? 0 })}</span>
      )}
      <AttachedFiles ids={step.pictures.map((picture) => picture.fileId)} />
      {step.error === null || stopped ? null : <span>{reason(step.error)}</span>}
    </li>
  );
}

function Shown({ detail, status, controls }: { detail: RunDetail; status: RunStatus; controls: boolean }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { run, steps, at } = detail;
  return (
    <>
      <div className="flex flex-wrap items-center gap-3">
        <h1 className="text-lg font-semibold">{localize(run.automationName, culture)}</h1>
        <span role="status">
          <RunStatusBadge status={status} />
        </span>
      </div>
      {controls && isOpen(status) ? <Controls run={run} status={status} /> : null}
      <Facts run={run} status={status} />
      <section aria-label={t('automations.run.steps')} className="flex flex-col gap-2 text-sm">
        <h2 className="font-semibold">{t('automations.run.steps')}</h2>
        {steps.length === 0 ? (
          <p className="text-wp-text-muted">{t('automations.run.noSteps')}</p>
        ) : (
          <ol className="flex flex-col gap-2">
            {steps.map((step) => (
              <StepLine key={step.number} step={step} over={!isOpen(status)} />
            ))}
          </ol>
        )}
        {isOpen(status) && at.length > 0 ? (
          <p>
            {t('automations.run.at')}{' '}
            <span className="font-mono" dir="ltr">
              {at.join(', ')}
            </span>
          </p>
        ) : null}
      </section>
    </>
  );
}

/** `/automations/runs/{id}`: one run with its steps (spec AUT §10). */
export function RunPage() {
  const { id = '' } = useParams();
  const t = useT('app');
  const errorText = useErrorText();
  const stale = useLiveStale();
  const live = useLiveRuns();
  const known = useRun(id, live);
  const automations = useAutomations();
  return (
    <div className="flex flex-col gap-4 p-4" data-testid="automation-run-page">
      <TabLink to="/automations" className="self-start text-sm underline">
        {t('automations.run.back')}
      </TabLink>
      {stale || known.outdated ? <StaleNote /> : null}
      {known.error === null ? null : <p role="alert">{errorText(known.error).title}</p>}
      {known.data === undefined ? (
        known.error === null ? (
          <p role="status">{t('synoptics.loading')}</p>
        ) : null
      ) : (
        <Shown
          detail={known.data}
          status={shownStatus(known.data.run, live)}
          controls={automations.data?.find((a) => a.id === known.data?.run.automationId)?.mayControl === true}
        />
      )}
    </div>
  );
}
