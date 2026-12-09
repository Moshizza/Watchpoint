import type { ApiError } from '@watchpoint/api-client';
import { ConfirmDialog, cn } from '@watchpoint/ui';
import { useEffect, useId, useRef, useState } from 'react';
import { CommandForm, hasParameters, parameterDefaults } from './CommandForm.tsx';
import { CommandStatus } from './CommandStatus.tsx';
import { useCancelCommand, useSendCommand } from './hooks.ts';
import { commandKey, isFinal, type AvailableCommand } from './model.ts';
import { useMyCommands } from './MyCommands.tsx';
import { StepUpDialog } from './StepUpDialog.tsx';
import { translateOr, useOperationText } from './text.ts';

/** How long the inline status stays after the command ended before it collapses into the journal (UIO §10.1). */
export const statusLingerMs = 10_000;

type Phase = 'idle' | 'parameters' | 'confirm' | 'stepUp';

export interface CommandButtonProps {
  deviceId: string;
  /** Display name of the device, named in the confirmation (UIO-U-074). */
  deviceName: string;
  available: AvailableCommand;
  className?: string;
}

/** Whether running the command asks for a reason (critical risk, or the server says so). */
export function reasonRequired(available: AvailableCommand): boolean {
  return available.requiresReason || available.effectiveRisk === 'critical';
}

/**
 * One command of a device (UIO §10.1): parameters form, confirmation by risk, step-up, four-eyes waiting state and the
 * inline status that follows the command on the `commands` topic.
 */
export function CommandButton({ deviceId, deviceName, available, className }: CommandButtonProps) {
  const { t, commandName, errorText } = useOperationText();
  const mine = useMyCommands();
  const send = useSendCommand();
  const cancel = useCancelCommand();
  const reasonId = useId();
  const [phase, setPhase] = useState<Phase>('idle');
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [reason, setReason] = useState('');
  const [trackedId, setTrackedId] = useState<string | undefined>();
  const [error, setError] = useState<ApiError | null>(null);
  // ConfirmDialog closes itself after onConfirm: that close must not count as a cancel.
  const confirmed = useRef(false);

  const name = commandName(available.command);
  const needsReason = reasonRequired(available);
  const item = trackedId === undefined ? undefined : mine.byId.get(trackedId);
  const tracking = trackedId !== undefined;

  // The status lingers 10 s after the end, then collapses (UIO-U-081); a later state (verified) restarts the wait.
  const ended = item !== undefined && isFinal(item.state);
  useEffect(() => {
    if (!ended) {
      return undefined;
    }
    const timer = setTimeout(() => setTrackedId(undefined), statusLingerMs);
    return () => clearTimeout(timer);
  }, [ended, item?.state]);

  const reset = () => {
    setPhase('idle');
    setReason('');
  };

  const submit = (stepUpToken?: string) => {
    setError(null);
    setPhase('idle');
    send.mutate(
      {
        body: {
          target: { deviceId },
          command: available.command,
          arguments: values,
          clientCommandId: crypto.randomUUID(),
          ...(reason.trim() === '' ? {} : { reason: reason.trim() }),
          ...(stepUpToken === undefined ? {} : { stepUpToken }),
        },
      },
      {
        onSuccess: (accepted) => setTrackedId(accepted.id),
        onError: (e) => setError(e),
        onSettled: () => setReason(''),
      },
    );
  };

  const afterParameters = () => {
    if (available.effectiveRisk === 'normal' && !needsReason && !available.requiresStepUp) {
      submit();
    } else {
      setPhase('confirm');
    }
  };

  const start = () => {
    setError(null);
    setValues(parameterDefaults(available));
    if (hasParameters(available)) {
      setPhase('parameters');
    } else {
      afterParameters();
    }
  };

  const confirmText = translateOr(
    t,
    commandKey(available.command, 'confirm'),
    t('commands.confirmFallback', { command: name, device: deviceName }),
  );

  return (
    <div className={cn('flex flex-col gap-1', className)} data-testid={`command-${available.command}`}>
      <button
        type="button"
        data-testid="command-button"
        data-risk={available.effectiveRisk}
        disabled={send.isPending || (tracking && !ended)}
        onClick={start}
        className={cn(
          'px-3 py-1.5 rounded text-sm font-medium border border-wp-border bg-wp-surface hover:bg-wp-surface-raised',
          'cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed',
          available.effectiveRisk === 'critical' && 'border-wp-state-alarm',
          available.effectiveRisk === 'sensitive' && 'border-wp-state-warning',
        )}
      >
        {name}
      </button>

      {phase === 'parameters' ? (
        <div data-testid="command-parameters" className="flex flex-col gap-2 p-3 rounded border border-wp-border">
          <CommandForm available={available} values={values} onChange={setValues} />
          <div className="flex justify-end gap-2">
            <button type="button" onClick={reset} className="px-3 py-1 text-sm cursor-pointer">
              {t('dialog.cancel')}
            </button>
            <button
              type="button"
              data-testid="command-parameters-send"
              onClick={afterParameters}
              className="px-3 py-1 text-sm rounded bg-wp-state-normal text-white cursor-pointer"
            >
              {t('commands.send')}
            </button>
          </div>
        </div>
      ) : null}

      <ConfirmDialog
        open={phase === 'confirm'}
        onOpenChange={(open) => {
          if (!open && !confirmed.current) {
            reset();
          }
          confirmed.current = false;
        }}
        onConfirm={() => {
          confirmed.current = true;
          if (available.requiresStepUp) {
            setPhase('stepUp');
          } else {
            submit();
          }
        }}
        title={t('commands.confirmTitle', { command: name, device: deviceName })}
        description={confirmText}
        isDestructive={available.effectiveRisk === 'critical'}
        confirmDisabled={needsReason && reason.trim() === ''}
      >
        <div className="flex flex-col gap-1.5">
          {available.effectiveRisk === 'critical' ? (
            <p className="text-xs text-wp-state-alarm">{t('commands.critical')}</p>
          ) : null}
          <label htmlFor={reasonId} className="text-sm font-medium">
            {needsReason ? t('commands.reason') : t('commands.reasonOptional')}
          </label>
          <textarea
            id={reasonId}
            data-testid="command-reason"
            required={needsReason}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            rows={2}
            className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
          />
          {needsReason && reason.trim() === '' ? (
            <span className="text-xs text-wp-text-muted">{t('commands.reasonRequired')}</span>
          ) : null}
        </div>
      </ConfirmDialog>

      <StepUpDialog open={phase === 'stepUp'} onCancel={reset} onVerified={(token) => submit(token)} />

      {send.isPending ? <CommandStatus item={undefined} /> : null}
      {tracking ? (
        <CommandStatus
          item={item}
          onCancel={() => {
            if (trackedId !== undefined) {
              cancel.mutate({ params: { path: { id: trackedId } } });
            }
          }}
        />
      ) : null}
      {error !== null ? (
        <span role="alert" data-testid="command-error" className="text-xs text-wp-state-alarm">
          {errorText(error)}
        </span>
      ) : null}
    </div>
  );
}
