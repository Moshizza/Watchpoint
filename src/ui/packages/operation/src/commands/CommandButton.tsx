import type { ApiError } from '@watchpoint/api-client';
import { cn } from '@watchpoint/ui';
import { useEffect, useState } from 'react';
import { useCommandPrompt } from './CommandPrompt.tsx';
import { CommandStatus } from './CommandStatus.tsx';
import { commandRequest, useCancelCommand, useSendCommand } from './hooks.ts';
import { isFinal, type AvailableCommand } from './model.ts';
import { useMyCommands } from './MyCommands.tsx';
import { useOperationText } from './text.ts';

export { reasonRequired } from './CommandPrompt.tsx';

/** How long the inline status stays after the command ended before it collapses into the journal (UIO §10.1). */
export const statusLingerMs = 10_000;

export interface CommandButtonProps {
  deviceId: string;
  /** Display name of the device, named in the confirmation (UIO-U-074). */
  deviceName: string;
  available: AvailableCommand;
  className?: string;
  /** Arguments the button fixes. */
  preset?: Readonly<Record<string, unknown>>;
  /** Words added to the confirmation. */
  note?: string;
}

/**
 * One command of a device (UIO §10.1): the prompt (parameters, confirmation by risk, step-up), then the inline status
 * that follows the command on the `commands` topic, with the four-eyes waiting state and cancel.
 */
export function CommandButton({ deviceId, deviceName, available, className, preset, note }: CommandButtonProps) {
  const { commandName, errorText } = useOperationText();
  const mine = useMyCommands();
  const send = useSendCommand();
  const cancel = useCancelCommand();
  const [trackedId, setTrackedId] = useState<string | undefined>();
  const [error, setError] = useState<ApiError | null>(null);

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

  const prompt = useCommandPrompt(
    available,
    deviceName,
    (submission) => {
      setError(null);
      send.mutate(
        {
          body: commandRequest({
            target: { deviceId },
            command: available.command,
            ...submission,
          }),
        },
        { onSuccess: (accepted) => setTrackedId(accepted.id), onError: (e) => setError(e) },
      );
    },
    { ...(preset === undefined ? {} : { preset }), ...(note === undefined ? {} : { note }) },
  );

  return (
    <div className={cn('flex flex-col gap-1', className)} data-testid={`command-${available.command}`}>
      <button
        type="button"
        data-testid="command-button"
        data-risk={available.effectiveRisk}
        disabled={send.isPending || (tracking && !ended)}
        onClick={() => {
          setError(null);
          prompt.start();
        }}
        className={cn(
          'px-3 py-1.5 rounded text-sm font-medium border border-wp-border bg-wp-surface hover:bg-wp-surface-raised',
          'cursor-pointer disabled:opacity-50 disabled:cursor-not-allowed',
          available.effectiveRisk === 'critical' && 'border-wp-state-alarm',
          available.effectiveRisk === 'sensitive' && 'border-wp-state-warning',
        )}
      >
        {commandName(available.command)}
      </button>
      {prompt.element}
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
