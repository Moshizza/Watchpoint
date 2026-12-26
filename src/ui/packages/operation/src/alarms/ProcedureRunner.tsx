import { useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture } from '@watchpoint/i18n';
import { localize, type LocalizedName } from '@watchpoint/model';
import { useEffect, useEffectEvent, useState } from 'react';
import { commandRequest, useAvailableCommands, useSendCommand } from '../commands/hooks.ts';
import { StepUpDialog } from '../commands/StepUpDialog.tsx';
import {
  procedureProgress,
  reachableSteps,
  type Procedure,
  type ProcedureAnswers,
  type ProcedureStep,
} from './procedure.ts';
import { keptQuery } from '../shared/keptQuery.ts';
import { AttachedFile, isFileId, maxFileBytes, photoTypes, refusalOf } from './files.tsx';
import { useAlarmText } from './text.ts';

/** A procedure text: a localized name, or plain text. */
export function useProcedureText() {
  const { culture } = useCulture();
  return (value: LocalizedName | string | undefined | null) =>
    value == null ? '' : typeof value === 'string' ? value : localize(value, culture);
}

/** ISO 8601 duration (`PT5M`, `PT30S`, `PT1H`) in milliseconds; 0 when unreadable. */
export function durationMs(iso: string | undefined): number {
  const match = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$/.exec(iso ?? '');
  if (match === null) {
    return 0;
  }
  const [, d = '0', h = '0', m = '0', s = '0'] = match;
  return ((Number(d) * 24 + Number(h)) * 60 + Number(m)) * 60_000 + Number(s) * 1000;
}

const clock = (ms: number) => {
  const total = Math.max(0, Math.ceil(ms / 1000));
  return `${Math.floor(total / 60)}:${String(total % 60).padStart(2, '0')}`;
};

interface StepProps {
  step: ProcedureStep;
  answered: string | undefined;
  alarmDevice: string | null;
  alarmId?: string | undefined;
  onAnswer(value: string): void;
  /** Preview of the procedure editor (UIF §9): action steps send nothing. */
  testMode?: boolean | undefined;
  /** Sends a photo for the alarm and answers its id, or nothing when it failed (said there); undefined in the preview. */
  sendPhoto?: ((file: File) => Promise<string | undefined>) | undefined;
}

function Choices({ step, answered, onAnswer }: StepProps) {
  const text = useProcedureText();
  return (
    <div className="flex flex-wrap gap-1" role="group" aria-label={text(step.label)}>
      {(step.parameters?.choices ?? []).map((choice) => (
        <button
          key={choice.value}
          type="button"
          aria-pressed={answered === choice.value}
          data-testid={`step-choice-${choice.value}`}
          className={`rounded border px-2 py-0.5 text-sm ${answered === choice.value ? 'border-wp-accent bg-wp-surface-raised' : 'border-wp-border'}`}
          onClick={() => onAnswer(choice.value)}
        >
          {text(choice.label)}
        </button>
      ))}
    </div>
  );
}

function Checklist({ step, answered, onAnswer }: StepProps) {
  const { t } = useAlarmText();
  const text = useProcedureText();
  const items = step.parameters?.items ?? [];
  const [ticked, setTicked] = useState<ReadonlySet<number>>(() => new Set(answered === undefined ? [] : items.keys()));
  return (
    <div className="flex flex-col gap-1">
      {items.map((item, index) => (
        <label key={index} className="flex items-center gap-1 text-sm">
          <input
            type="checkbox"
            data-testid={`step-check-${index}`}
            checked={ticked.has(index)}
            disabled={answered !== undefined}
            onChange={(e) => {
              const next = new Set(ticked);
              if (e.target.checked) {
                next.add(index);
              } else {
                next.delete(index);
              }
              setTicked(next);
            }}
          />
          {text(item)}
        </label>
      ))}
      {answered === undefined ? (
        <button
          type="button"
          data-testid="step-confirm"
          className="self-start rounded border border-wp-border px-2 text-sm"
          disabled={ticked.size < items.length}
          onClick={() => onAnswer([...ticked].sort((a, b) => a - b).join(','))}
        >
          {t('alarms.procedure.confirm')}
        </button>
      ) : null}
    </div>
  );
}

/** A photo is sent for the alarm, and the answer names it (ALM §7.5); in the preview it stays here and its name stands for it. */
function Photo({ answered, onAnswer, sendPhoto }: StepProps) {
  const { t } = useAlarmText();
  const [sending, setSending] = useState(false);
  const [refused, setRefused] = useState(false);
  if (answered !== undefined) {
    return isFileId(answered) ? (
      <AttachedFile id={answered} />
    ) : (
      <span className="text-sm" data-testid="step-photo-attached">
        {t('alarms.procedure.photoAttached')}: {answered}
      </span>
    );
  }
  const choose = async (file: File) => {
    const wrong = refusalOf(file) !== undefined || !file.type.startsWith('image/');
    setRefused(wrong);
    if (wrong) {
      return;
    }
    if (sendPhoto === undefined) {
      onAnswer(file.name);
      return;
    }
    setSending(true);
    try {
      const id = await sendPhoto(file);
      if (id !== undefined) {
        onAnswer(id);
      }
    } finally {
      setSending(false);
    }
  };
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label className="flex items-center gap-1">
        {t('alarms.procedure.photo')}
        <input
          type="file"
          accept={photoTypes.join(',')}
          data-testid="step-photo"
          disabled={sending}
          onChange={(e) => {
            const file = e.target.files?.[0];
            if (file !== undefined) {
              void choose(file);
            }
            // The same photo can be chosen again when it was not sent.
            e.target.value = '';
          }}
        />
      </label>
      <span role="status" data-testid="step-photo-sending" className="text-xs text-wp-text-muted">
        {sending ? t('alarms.procedure.photoSending') : ''}
      </span>
      {refused ? (
        <span role="alert" data-testid="step-photo-refused" className="text-xs text-wp-state-alarm">
          {t('alarms.procedure.photoRefused', { max: maxFileBytes / 1024 / 1024 })}
        </span>
      ) : null}
    </div>
  );
}

function Input(props: StepProps) {
  const { step, answered, onAnswer } = props;
  const { t } = useAlarmText();
  const [value, setValue] = useState(answered ?? '');
  const type = step.parameters?.type ?? 'text';
  if (type === 'choice') {
    return <Choices {...props} />;
  }
  if (type === 'photo') {
    return <Photo {...props} />;
  }
  return (
    <form
      className="flex gap-1"
      onSubmit={(e) => {
        e.preventDefault();
        if (value.trim() !== '') {
          onAnswer(value.trim());
        }
      }}
    >
      <input
        type={type === 'number' ? 'number' : 'text'}
        aria-label={t('alarms.procedure.title')}
        data-testid="step-input"
        className="rounded border border-wp-border px-1 text-sm"
        value={value}
        onChange={(e) => setValue(e.target.value)}
      />
      <button type="submit" data-testid="step-save" className="rounded border border-wp-border px-2 text-sm">
        {t('alarms.procedure.save')}
      </button>
    </form>
  );
}

function Call({ step, answered, onAnswer }: StepProps) {
  const { t } = useAlarmText();
  const phone = step.parameters?.phone;
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      {phone === undefined ? (
        <span>{t('alarms.procedure.contactLocation')}</span>
      ) : (
        <a href={`tel:${phone}`} data-testid="step-call" className="underline">
          {t('alarms.procedure.call', { phone })}
        </a>
      )}
      {answered === undefined ? (
        <button
          type="button"
          data-testid="step-done"
          className="rounded border border-wp-border px-2"
          onClick={() => onAnswer('called')}
        >
          {t('alarms.procedure.done')}
        </button>
      ) : null}
    </div>
  );
}

interface AutomationInfo {
  id: string;
  name: LocalizedName;
  mayStart: boolean;
  needsStepUp: boolean;
}

/**
 * Action step that starts an automation (ALM §12), with the rights of the operator and, when the server says so, a fresh proof. The alarm and the step name the
 * start, so that pressing twice starts it once.
 */
function StartAutomation({ step, answered, alarmId, onAnswer }: StepProps) {
  const { t, errorText } = useAlarmText();
  const id = step.parameters?.automation;
  const known = keptQuery(useApiQuery<AutomationInfo[]>('/api/v1/automations', undefined, { staleTime: 60_000 }));
  const start = useApiMutation<{ run: string }>('POST', '/api/v1/automations/{id}/start');
  const [proving, setProving] = useState(false);
  const found = known.data?.find((a) => a.id === id);
  const allowed = found?.mayStart === true;
  const run = (stepUpToken?: string) => {
    start.mutate(
      {
        params: { path: { id } },
        body: {
          parameters: step.parameters?.parameters ?? {},
          ...(alarmId === undefined ? {} : { clientKey: `${alarmId.replaceAll('-', '')}${step.id}` }),
          ...(stepUpToken === undefined ? {} : { stepUpToken }),
        },
      },
      { onSuccess: (started) => onAnswer(started.run) },
    );
  };
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm">
      <button
        type="button"
        data-testid="step-run"
        className="rounded border border-wp-border px-2"
        disabled={!allowed || answered !== undefined || start.isPending}
        title={allowed ? undefined : t('alarms.procedure.actionRefused')}
        onClick={() => {
          if (found?.needsStepUp === true) {
            setProving(true);
          } else {
            run();
          }
        }}
      >
        {t('alarms.procedure.run')}
      </button>
      {(known.data !== undefined || known.error?.status === 403) && !allowed ? (
        <span className="text-wp-text-muted" data-testid="step-run-refused">
          {t('alarms.procedure.actionRefused')}
        </span>
      ) : null}
      {start.error === null ? null : (
        <span role="alert" className="text-wp-state-alarm" data-testid="step-run-error">
          {errorText(start.error)}
        </span>
      )}
      <StepUpDialog
        open={proving}
        onCancel={() => setProving(false)}
        onVerified={(token) => {
          setProving(false);
          run(token);
        }}
      />
    </div>
  );
}

/** Action step: a device command, offered only when the server lists it for the caller (UIO-U-049). */
function Action(props: StepProps) {
  const { step, answered, alarmDevice, onAnswer, testMode } = props;
  const { t } = useAlarmText();
  const command = step.parameters?.command;
  const device = command?.device ?? alarmDevice ?? undefined;
  const available = useAvailableCommands(command === undefined || testMode === true ? undefined : device);
  const send = useSendCommand();
  const allowed = available.data?.some((a) => a.command === command?.path) === true;
  if (testMode === true) {
    return (
      <button
        type="button"
        data-testid="step-run"
        className="self-start rounded border border-wp-border px-2 text-sm"
        disabled={answered !== undefined}
        onClick={() => onAnswer('test')}
      >
        {t('alarms.procedure.run')}
      </button>
    );
  }
  if (step.parameters?.automation !== undefined) {
    return <StartAutomation {...props} />;
  }
  if (command === undefined || device === undefined) {
    return null;
  }
  return (
    <div className="flex items-center gap-2 text-sm">
      <button
        type="button"
        data-testid="step-run"
        className="rounded border border-wp-border px-2"
        disabled={!allowed || answered !== undefined || send.isPending}
        title={allowed ? undefined : t('alarms.procedure.actionRefused')}
        onClick={() => {
          send.mutate(
            {
              body: commandRequest({
                target: { deviceId: device },
                command: command.path,
                arguments: command.arguments ?? {},
              }),
            },
            { onSuccess: (accepted) => onAnswer(accepted.id) },
          );
        }}
      >
        {t('alarms.procedure.run')}
      </button>
      {available.data !== undefined && !allowed ? (
        <span className="text-wp-text-muted" data-testid="step-run-refused">
          {t('alarms.procedure.actionRefused')}
        </span>
      ) : null}
    </div>
  );
}

function Wait({ step, answered, onAnswer }: StepProps) {
  const { t } = useAlarmText();
  const total = durationMs(step.parameters?.duration);
  const [endsAt, setEndsAt] = useState<number>();
  const [now, setNow] = useState(() => Date.now());
  const [over, setOver] = useState(false);
  const finish = useEffectEvent(() => {
    setOver(true);
    onAnswer('waited');
  });
  // Not on `onAnswer`: it is new in every render of the parent, and each one would start the interval again.
  useEffect(() => {
    if (endsAt === undefined || over || answered !== undefined) {
      return undefined;
    }
    const timer = setInterval(() => {
      const current = Date.now();
      setNow(current);
      if (current >= endsAt) {
        clearInterval(timer);
        finish();
      }
    }, 250);
    return () => clearInterval(timer);
  }, [endsAt, over, answered]);
  if (answered !== undefined) {
    return <span className="text-sm">{t('alarms.procedure.waitDone')}</span>;
  }
  if (over) {
    // The wait is over but its answer was not saved: the user sends it again.
    return (
      <button
        type="button"
        data-testid="step-done"
        className="self-start rounded border border-wp-border px-2 text-sm"
        onClick={() => onAnswer('waited')}
      >
        {t('alarms.procedure.done')}
      </button>
    );
  }
  if (endsAt === undefined) {
    return (
      <button
        type="button"
        data-testid="step-wait-start"
        className="self-start rounded border border-wp-border px-2 text-sm"
        onClick={() => {
          const start = Date.now();
          setNow(start);
          setEndsAt(start + total);
        }}
      >
        {t('alarms.procedure.startWait')}
      </button>
    );
  }
  return (
    <span role="timer" className="text-sm tabular-nums" data-testid="step-wait">
      {t('alarms.procedure.wait', { remaining: clock(endsAt - now) })}
    </span>
  );
}

function Step(props: StepProps & { number: number }) {
  const { step, answered, onAnswer } = props;
  const { t } = useAlarmText();
  const text = useProcedureText();
  let body = null;
  switch (step.kind) {
    case 'instruction':
      body =
        answered === undefined ? (
          <button
            type="button"
            data-testid="step-done"
            className="self-start rounded border border-wp-border px-2 text-sm"
            onClick={() => onAnswer('done')}
          >
            {t('alarms.procedure.done')}
          </button>
        ) : null;
      break;
    case 'checklist':
      body = <Checklist {...props} />;
      break;
    case 'question':
      body = <Choices {...props} />;
      break;
    case 'input':
      body = <Input {...props} />;
      break;
    case 'call':
      body = <Call {...props} />;
      break;
    case 'action':
      body = <Action {...props} />;
      break;
    case 'wait':
      body = <Wait {...props} />;
      break;
  }
  return (
    <li
      className="flex flex-col gap-1 rounded border border-wp-border p-2"
      data-testid="procedure-step"
      data-step={step.id}
      data-answered={answered === undefined ? 'false' : 'true'}
    >
      <span className="flex items-center gap-2 text-sm font-medium">
        <span aria-hidden="true">{answered === undefined ? `${props.number}.` : '✓'}</span>
        {text(step.label)}
        {step.mandatory ? (
          <span className="rounded bg-wp-surface-raised px-1 text-xs" data-testid="step-mandatory">
            {t('alarms.procedure.mandatory')}
          </span>
        ) : null}
      </span>
      {body}
    </li>
  );
}

export interface ProcedureRunnerProps {
  procedure: Procedure;
  /** Saved answers merged with the ones just given (branching follows them at once). */
  answers: ProcedureAnswers;
  alarmDevice: string | null;
  /** The alarm, for what must happen once for it. */
  alarmId?: string;
  onAnswer(stepId: string, value: string): void;
  /** Read-only test mode (procedure editor preview, UIF §9): answers stay local and action steps send nothing. */
  testMode?: boolean;
  /** Sends the photo of a step for the alarm (ALM §7.5); without it the name of the photo stands for it. */
  sendPhoto?: (file: File) => Promise<string | undefined>;
}

/**
 * Runs an alarm's procedure (UIO §8, ALM §12): the reachable steps in order, each answered and saved at once;
 * question answers follow the step's branches; a progress indicator.
 */
export function ProcedureRunner({
  procedure,
  answers,
  alarmDevice,
  alarmId,
  onAnswer,
  testMode,
  sendPhoto,
}: ProcedureRunnerProps) {
  const { t } = useAlarmText();
  const text = useProcedureText();
  const steps = reachableSteps(procedure, answers);
  const progress = procedureProgress(procedure, answers);
  return (
    <section aria-label={t('alarms.procedure.title')} data-testid="procedure" className="flex flex-col gap-2">
      <h3 className="flex items-center justify-between text-sm font-semibold">
        <span>
          {t('alarms.procedure.title')}: {text(procedure.name)}
        </span>
        <span
          role="progressbar"
          aria-valuemin={0}
          aria-valuemax={progress.total}
          aria-valuenow={progress.done}
          aria-label={t('alarms.procedure.title')}
          data-testid="procedure-progress"
          className="text-xs font-normal text-wp-text-muted"
        >
          {t('alarms.procedure.progress', progress)}
        </span>
      </h3>
      <ol className="flex flex-col gap-2">
        {steps.map((step, index) => (
          <Step
            key={step.id}
            step={step}
            number={index + 1}
            answered={answers[step.id]?.value}
            alarmDevice={alarmDevice}
            alarmId={alarmId}
            testMode={testMode}
            sendPhoto={sendPhoto}
            onAnswer={(value) => onAnswer(step.id, value)}
          />
        ))}
      </ol>
    </section>
  );
}
