import { useDeviceState } from '@watchpoint/live';
import { ErrorView, ProblemToast, StateBadge } from '@watchpoint/ui';
import { X } from 'lucide-react';
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { StaleNote } from '../shared/StaleNote.tsx';
import { toBadgeState } from '../shared/states.ts';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { DeviceActions } from '../app/DeviceActions.tsx';
import { DeviceContext } from '../app/DeviceContext.tsx';
import { useAcknowledge } from './actions.ts';
import { bandColours } from './AlarmRow.tsx';
import { useAlarms, useAlarmSource } from './AlarmsContext.tsx';
import { CloseDialog, CommentBox, ShelveDialog, TransferDialog, type TransferTarget } from './dialogs.tsx';
import { useSendFiles } from './files.tsx';
import { entriesOf, historyHolds, useFollowHistory, useFollowMessages, type AwaitedEntry } from './history.ts';
import { useAlarmAction, useAlarmDetail, useAnswerStep, useInvalidateAlarm } from './hooks.ts';
import { isUnacknowledged, type AlarmItem } from './model.ts';
import { missingMandatory, type ProcedureAnswers } from './procedure.ts';
import { ProcedureRunner, useProcedureText } from './ProcedureRunner.tsx';
import { useAlarmText } from './text.ts';
import { Timeline } from './Timeline.tsx';

interface Problem {
  code: string;
  args?: Readonly<Record<string, unknown>>;
}

function SourceState({ device }: { device: string | null }) {
  const state = useDeviceState(device ?? undefined);
  return device === null ? null : <StateBadge state={toBadgeState(state?.overall)} />;
}

function Row(props: { label: string; children: ReactNode; testId?: string }) {
  return (
    <>
      <dt className="text-wp-text-muted">{props.label}</dt>
      <dd data-testid={props.testId}>{props.children}</dd>
    </>
  );
}

function Summary({ alarm, resolvedAt }: { alarm: AlarmItem; resolvedAt: string | undefined }) {
  const { t, title, band, state, time } = useAlarmText();
  const { siteZone } = useAlarms();
  const source = useAlarmSource(alarm.device);
  return (
    <section aria-label={t('alarms.details.summary')} className="flex flex-col gap-2" data-testid="alarm-summary">
      <div className="flex items-center gap-2">
        <span aria-hidden="true" className={`h-6 w-1.5 rounded ${bandColours[alarm.band] ?? 'bg-slate-300'}`} />
        <span className="text-xs font-semibold uppercase" data-testid="details-band">
          {band(alarm.band)}
        </span>
        <span className="text-xs text-wp-text-muted">{t('alarms.details.priority', { priority: alarm.priority })}</span>
        <span className="text-xs" data-testid="details-state">
          {state(alarm.state)}
        </span>
      </div>
      <h2 className="text-lg font-semibold" data-testid="details-title">
        {title(alarm)}
      </h2>
      <div className="flex items-center gap-2 text-sm" data-testid="details-source">
        <span>{source.name}</span>
        <SourceState device={alarm.device} />
      </div>
      {source.path.length > 0 ? (
        <nav
          aria-label={t('alarms.columns.location')}
          className="text-xs text-wp-text-muted"
          data-testid="details-location"
        >
          {source.path.join(' › ')}
        </nav>
      ) : null}
      <dl className="grid grid-cols-[max-content_1fr] gap-x-3 gap-y-0.5 text-sm">
        <Row label={t('alarms.details.raised')} testId="details-raised">
          {time(alarm.raisedAt, siteZone)}
        </Row>
        {alarm.acknowledgedAt === null ? null : (
          <Row label={t('alarms.details.acknowledged')} testId="details-acknowledged">
            {time(alarm.acknowledgedAt, siteZone)}
          </Row>
        )}
        {resolvedAt === undefined ? null : (
          <Row label={t('alarms.details.resolved')} testId="details-resolved">
            {time(resolvedAt, siteZone)}
          </Row>
        )}
        <Row label={t('alarms.details.owner')} testId="details-owner">
          {alarm.ownerUser !== null
            ? (alarm.ownerUserName ?? t('alarms.unknownUser'))
            : alarm.ownerGroup !== null
              ? (alarm.ownerGroupName ?? t('alarms.unknownGroup'))
              : t('alarms.noOwner')}
        </Row>
        <Row label={t('alarms.details.occurrences')} testId="details-count">
          {alarm.count}
        </Row>
        {alarm.count > 1 ? (
          <>
            <Row label={t('alarms.details.firstOccurrence')}>{time(alarm.raisedAt, siteZone)}</Row>
            <Row label={t('alarms.details.lastOccurrence')} testId="details-last">
              {time(alarm.lastOccurrenceAt, siteZone)}
            </Row>
          </>
        ) : null}
        <Row label={t('alarms.details.rule')}>{alarm.ruleKey}</Row>
        {alarm.escalationLevel > 0 ? (
          <Row label={t('alarms.timeline.kinds.escalated')} testId="details-escalation">
            {t('alarms.details.escalation', { level: alarm.escalationLevel })}
          </Row>
        ) : null}
      </dl>
    </section>
  );
}

const isProblem = (error: unknown): error is Problem =>
  error !== null && typeof error === 'object' && typeof (error as Problem).code === 'string';

/**
 * Alarm details (UIO §8): summary with the source's live state, procedure runner, timeline, comment box and the
 * operator actions. The live item of the `alarms` topic wins over the fetched one, so a change (resolved, taken by
 * someone…) shows at once; the timeline is re-read when the live item moves, and again until the history, written a
 * moment later, holds the change or the user's own comment or answer.
 */
export function AlarmDetails(props: { id: string; raisedAt?: string | undefined; onClose?: () => void }) {
  const { id, raisedAt, onClose } = props;
  const { t, errorText, culture } = useAlarmText();
  const text = useProcedureText();
  const { live, me, siteZone } = useAlarms();
  const detail = useAlarmDetail(id, raisedAt);
  const liveStale = useLiveStale();
  const invalidate = useInvalidateAlarm();
  const { acknowledge } = useAcknowledge();
  const take = useAlarmAction('take');
  const transfer = useAlarmAction('transfer');
  const shelve = useAlarmAction('shelve');
  const unshelve = useAlarmAction('unshelve');
  const close = useAlarmAction('close');
  const comment = useAlarmAction('comment');
  const answer = useAnswerStep();
  const sendFiles = useSendFiles(id);
  const [given, setGiven] = useState<ProcedureAnswers>({});
  const [dialog, setDialog] = useState<'transfer' | 'shelve' | 'close'>();
  const [reportRequired, setReportRequired] = useState(false);
  const [awaited, setAwaited] = useState<AwaitedEntry[]>([]);

  const liveItem = live.items.get(id);
  const alarm = liveItem ?? detail.data?.alarm;
  const stamp =
    liveItem === undefined
      ? 'gone'
      : [
          liveItem.state,
          liveItem.count,
          liveItem.ownerUser,
          liveItem.ownerGroup,
          liveItem.escalationLevel,
          liveItem.acknowledgedAt,
        ].join('|');
  const first = useRef(true);
  useEffect(() => {
    if (first.current) {
      first.current = false;
      return;
    }
    void invalidate(id);
  }, [stamp, id, invalidate]);

  const entries = detail.data?.timeline;
  const pending = awaited.filter((a) => a.alarmId === id && entriesOf(entries ?? [], a.kind, me) <= a.before);
  // The history of an old alarm is all there will be.
  const behind =
    !detail.past &&
    alarm !== undefined &&
    entries !== undefined &&
    (pending.length > 0 || !historyHolds(alarm, entries));
  const reread = useCallback(() => invalidate(id), [id, invalidate]);
  const history = useFollowHistory(behind, `${id}|${stamp}|${alarm?.priority}|${awaited.length}`, reread);
  useFollowMessages(!detail.past && entries !== undefined && !behind, reread);
  const awaitEntry = (kind: AwaitedEntry['kind']) =>
    setAwaited((previous) => {
      const earlier = previous.findLast((a) => a.alarmId === id && a.kind === kind);
      const before = Math.max(entriesOf(entries ?? [], kind, me), earlier === undefined ? 0 : earlier.before + 1);
      return [...previous, { alarmId: id, kind, before }];
    });

  const fail = useCallback(
    (error: unknown) => ProblemToast.error(isProblem(error) ? errorText(error) : String(error)),
    [errorText],
  );
  const run = useCallback(
    async (mutation: ReturnType<typeof useAlarmAction>, body?: object) => {
      try {
        await mutation.mutateAsync({ params: { path: { id } }, ...(body === undefined ? {} : { body }) });
        return true;
      } catch (error) {
        fail(error);
        return false;
      }
    },
    [id, fail],
  );

  if (detail.error !== null && alarm === undefined) {
    return detail.error.code === 'alarms.not_found' ? (
      <p role="status">{t('alarms.details.notFound')}</p>
    ) : (
      <ErrorView
        message={errorText(detail.error)}
        {...(detail.error.traceId ? { traceId: detail.error.traceId } : {})}
      />
    );
  }
  if (alarm === undefined) {
    return <p role="status">{t('alarms.loading')}</p>;
  }

  const procedure = detail.data?.procedure ?? null;
  const answers: ProcedureAnswers = { ...(detail.data?.procedureAnswers ?? {}), ...given };
  const missing = procedure === null ? [] : missingMandatory(procedure, answers);
  const timeline = detail.data?.timeline ?? [];
  const resolvedAt = [...timeline].reverse().find((e) => e.kind === 'alarm.resolved')?.time;
  const stepLabel = (stepId: string) => {
    const step = procedure?.steps.find((s) => s.id === stepId);
    return step === undefined ? stepId : text(step.label);
  };
  const open = alarm.state !== 'closed';
  // Until the rights are read nothing is disabled: the server decides in any case.
  const may = detail.data?.rights;
  const refused: string[] = [];

  const sendPhoto = async (file: File) => {
    try {
      return (await sendFiles([file], () => undefined))[0];
    } catch (error) {
      fail(error);
      return undefined;
    }
  };

  const onAnswer = (stepId: string, value: string) => {
    setGiven((previous) => ({ ...previous, [stepId]: { value } }));
    answer.mutate(
      { params: { path: { id, stepId } }, body: { value } },
      {
        onSuccess: () => awaitEntry('alarm.procedureAnswered'),
        onError: (error) => {
          setGiven((previous) => Object.fromEntries(Object.entries(previous).filter(([key]) => key !== stepId)));
          fail(error);
        },
      },
    );
  };

  const button = (key: string, label: string, onClick: () => void, allowed = true) => {
    if (!allowed) {
      refused.push(label);
    }
    return (
      <button
        key={key}
        type="button"
        data-testid={`details-${key}`}
        disabled={!allowed}
        aria-describedby={allowed ? undefined : 'alarm-actions-refused'}
        className="rounded border border-wp-border px-2 py-0.5 text-sm disabled:opacity-50 disabled:cursor-not-allowed"
        onClick={onClick}
      >
        {label}
      </button>
    );
  };

  return (
    <article
      aria-label={t('alarms.details.title')}
      data-testid="alarm-details"
      data-alarm={id}
      className="flex flex-col gap-3"
    >
      {onClose === undefined ? null : (
        <button
          type="button"
          aria-label={t('alarms.details.closeDetails')}
          data-testid="details-dismiss"
          className="self-end rounded p-1 hover:bg-wp-surface-raised"
          onClick={onClose}
        >
          <X className="h-4 w-4" aria-hidden="true" />
        </button>
      )}
      {liveStale || detail.outdated ? <StaleNote /> : null}
      <Summary alarm={alarm} resolvedAt={resolvedAt} />
      {alarm.device === null ? null : <DeviceActions deviceId={alarm.device} />}
      {open ? (
        <div role="toolbar" aria-label={t('alarms.columns.actions')} className="flex flex-wrap gap-1">
          {isUnacknowledged(alarm)
            ? button(
                'acknowledge',
                t('alarms.actions.acknowledge'),
                () => void acknowledge(id),
                may?.acknowledge ?? alarm.mayAcknowledge,
              )
            : null}
          {alarm.ownerUser === me
            ? null
            : button('take', t('alarms.actions.take'), () => void run(take), may?.transfer)}
          {button('transfer', t('alarms.actions.transfer'), () => setDialog('transfer'), may?.transfer)}
          {alarm.state === 'shelved'
            ? button('unshelve', t('alarms.actions.unshelve'), () => void run(unshelve), may?.shelve)
            : button('shelve', t('alarms.actions.shelve'), () => setDialog('shelve'), may?.shelve)}
          {button('close', t('alarms.actions.close'), () => setDialog('close'), may?.close)}
        </div>
      ) : null}
      {refused.length > 0 ? (
        <p id="alarm-actions-refused" data-testid="details-refused" className="text-sm text-wp-text-muted">
          {t('alarms.refused.actions', { actions: new Intl.ListFormat(culture).format(refused) })}
        </p>
      ) : null}
      {/* Under the actions: pictures must not push them away. */}
      {alarm.device === null ? null : (
        <DeviceContext deviceId={alarm.device} moment={{ at: alarm.raisedAt, zone: siteZone }} />
      )}
      {procedure === null ? null : (
        <>
          {open && may?.acknowledge === false ? (
            <p id="alarm-steps-refused" data-testid="steps-refused" className="text-sm text-wp-text-muted">
              {t('alarms.refused.steps')}
            </p>
          ) : null}
          <fieldset
            className="contents [&:disabled_:is(button,input,textarea,select)]:cursor-not-allowed [&:disabled_:is(button,input,textarea,select)]:opacity-50"
            disabled={may?.acknowledge === false}
            aria-describedby={may?.acknowledge === false ? 'alarm-steps-refused' : undefined}
          >
            <ProcedureRunner
              procedure={procedure}
              answers={answers}
              alarmDevice={alarm.device}
              alarmId={alarm.id}
              onAnswer={onAnswer}
              sendPhoto={sendPhoto}
            />
          </fieldset>
        </>
      )}
      <Timeline entries={timeline} stepLabel={stepLabel} />
      {history.gaveUp ? (
        <p role="status" data-testid="timeline-behind" className="text-sm text-wp-text-muted">
          {t('alarms.timeline.behind')}{' '}
          <button type="button" data-testid="timeline-reload" className="underline" onClick={history.retry}>
            {t('alarms.timeline.reload')}
          </button>
        </p>
      ) : null}
      {open ? (
        <CommentBox
          key={id}
          allowed={may?.comment !== false}
          pending={comment.isPending}
          onSend={async (value, files, onFile) => {
            let attachments: string[];
            try {
              attachments = await sendFiles(files, onFile);
            } catch (error) {
              fail(error);
              return false;
            }
            const sent = await run(comment, { text: value, ...(attachments.length === 0 ? {} : { attachments }) });
            if (sent) {
              awaitEntry('alarm.commented');
            }
            return sent;
          }}
        />
      ) : null}
      <TransferDialog
        open={dialog === 'transfer'}
        onOpenChange={(o) => setDialog(o ? 'transfer' : undefined)}
        onTransfer={(target: TransferTarget) => void run(transfer, target)}
      />
      <ShelveDialog
        open={dialog === 'shelve'}
        onOpenChange={(o) => setDialog(o ? 'shelve' : undefined)}
        maxSeconds={may?.maxShelveSeconds}
        onShelve={(durationSeconds, reason) => void run(shelve, { durationSeconds, reason })}
      />
      <CloseDialog
        open={dialog === 'close'}
        onOpenChange={(o) => setDialog(o ? 'close' : undefined)}
        reportRequired={reportRequired}
        missingSteps={missing.map((s) => text(s.label))}
        onClose={(report) => {
          void close
            .mutateAsync({ params: { path: { id } }, body: report === undefined ? {} : { report } })
            .catch((error: unknown) => {
              if (isProblem(error) && error.code === 'alarms.close.report_required') {
                setReportRequired(true);
                setDialog('close');
              }
              fail(error);
            });
        }}
      />
    </article>
  );
}
