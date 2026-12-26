import { useQueries } from '@tanstack/react-query';
import type { ApiError } from '@watchpoint/api-client';
import { useApiClient } from '@watchpoint/api-client/react';
import { useEffect, useState } from 'react';
import { useCommandPrompt, type CommandSubmission } from './CommandPrompt.tsx';
import { CommandStatus } from './CommandStatus.tsx';
import {
  commonBatchableCommands,
  useCommandGroup,
  useInvalidateCommandGroup,
  useLiveCommandGroups,
  useRetryGroup,
  commandRequest,
  useSendCommand,
} from './hooks.ts';
import { useErrorText } from '../shared/errors.ts';
import { keptQueries } from '../shared/keptQuery.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import type { AvailableCommand, CommandGroupItem } from './model.ts';
import { useOperationText } from './text.ts';

export interface BulkTarget {
  id: string;
  name: string;
}

export interface BulkCommandsProps {
  /** The multi-selection of the device list (UIO §5.2). */
  devices: readonly BulkTarget[];
  /** Only this command, with what a button fixes (a plan's group button). */
  only?: string;
  preset?: Readonly<Record<string, unknown>>;
  note?: string;
}

const availablePath = '/api/v1/devices/{id}/commands';

/** Commands available on every selected device and batchable, sent as one group with a progress panel (UIO §10.1). */
export function BulkCommands({ devices, only, preset, note }: BulkCommandsProps) {
  const { t, errorText } = useOperationText();
  const problemText = useErrorText();
  const api = useApiClient();
  const send = useSendCommand();
  const [groupId, setGroupId] = useState<string | undefined>();
  const [error, setError] = useState<ApiError | null>(null);

  // Same query keys as useAvailableCommands, so the cache is shared with the device pages.
  const lists = useQueries({
    queries: devices.map((device) => {
      const params = { path: { id: device.id } };
      return {
        queryKey: [availablePath, params],
        queryFn: async () => {
          const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
          return (await get(availablePath, { params })).data as AvailableCommand[];
        },
        staleTime: 60_000,
      };
    }),
    combine: keptQueries<AvailableCommand[]>,
  });
  const refused = lists.find((q) => q.error !== null)?.error;
  const loaded = lists.every((q) => q.data !== undefined);
  // A few small lists: intersected on every render.
  const common = (loaded ? commonBatchableCommands(lists.map((q) => q.data ?? [])) : []).filter(
    (c) => only === undefined || c.command === only,
  );
  const target = t('commands.bulk.title', { count: devices.length });

  const run = (available: AvailableCommand, submission: CommandSubmission) => {
    setError(null);
    send.mutate(
      {
        body: commandRequest({
          target: { deviceIds: devices.map((d) => d.id) },
          command: available.command,
          ...submission,
        }),
      },
      { onSuccess: (accepted) => setGroupId(accepted.id), onError: (e) => setError(e) },
    );
  };

  return (
    <section aria-label={target} data-testid="bulk-commands" className="flex flex-col gap-3">
      <h3 className="text-sm font-semibold">{target}</h3>
      {lists.some((q) => q.outdated) ? <StaleNote /> : null}
      {refused ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {problemText(refused).title}
        </span>
      ) : null}
      {loaded && common.length === 0 ? <p className="text-sm text-wp-text-muted">{t('commands.bulk.none')}</p> : null}
      <div className="flex flex-wrap gap-2">
        {common.map((available) => (
          <BulkCommandButton
            key={available.command}
            available={available}
            target={target}
            disabled={send.isPending}
            fixed={{ ...(preset === undefined ? {} : { preset }), ...(note === undefined ? {} : { note }) }}
            onSubmit={(submission) => run(available, submission)}
          />
        ))}
      </div>
      {error !== null ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {errorText(error)}
        </span>
      ) : null}
      {groupId !== undefined ? (
        <BulkProgress key={groupId} groupId={groupId} devices={devices} available={common} onRetried={setGroupId} />
      ) : null}
    </section>
  );
}

function BulkCommandButton(props: {
  available: AvailableCommand;
  target: string;
  disabled: boolean;
  fixed: { preset?: Readonly<Record<string, unknown>>; note?: string };
  onSubmit: (submission: CommandSubmission) => void;
}) {
  const { commandName } = useOperationText();
  const prompt = useCommandPrompt(props.available, props.target, props.onSubmit, props.fixed);
  return (
    <div className="flex flex-col gap-1">
      <button
        type="button"
        data-testid="bulk-command-button"
        disabled={props.disabled}
        onClick={prompt.start}
        className="px-3 py-1.5 rounded text-sm font-medium border border-wp-border bg-wp-surface cursor-pointer disabled:opacity-50"
      >
        {commandName(props.available.command)}
      </button>
      {prompt.element}
    </div>
  );
}

function failedCount(group: CommandGroupItem): number {
  return group.failed + group.timedOut + group.rejected + group.unverified;
}

/** Per-device results of a group, from the `commandGroups` topic and `GET /command-groups/{id}` (UIO-U-083). */
function BulkProgress(props: {
  groupId: string;
  devices: readonly BulkTarget[];
  available: readonly AvailableCommand[];
  onRetried: (groupId: string) => void;
}) {
  const { t, errorText } = useOperationText();
  const problemText = useErrorText();
  const live = useLiveCommandGroups([props.groupId]);
  const details = useCommandGroup(props.groupId);
  const liveStale = useLiveStale();
  const invalidate = useInvalidateCommandGroup();
  const retry = useRetryGroup();
  const group = live.items.get(props.groupId);
  const command = props.available.find((a) => a.command === (group?.command ?? details.data?.command));

  // Refresh the children whenever the live counters move.
  const counters = group === undefined ? '' : JSON.stringify(group);
  useEffect(() => {
    if (counters !== '') {
      void invalidate(props.groupId);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [counters, props.groupId]);

  const prompt = useCommandPrompt(command, t('commands.bulk.retryFailed'), (submission) => {
    retry.mutate(
      {
        params: { path: { id: props.groupId } },
        body: { reason: submission.reason, stepUpToken: submission.stepUpToken },
      },
      { onSuccess: (accepted) => props.onRetried(accepted.id) },
    );
  });

  const names = new Map(props.devices.map((d) => [d.id, d.name]));
  const total = group?.total ?? details.data?.children.length ?? props.devices.length;
  const done = group === undefined ? 0 : group.total - group.pending;
  return (
    <div data-testid="bulk-progress" className="flex flex-col gap-2 p-3 rounded border border-wp-border">
      {liveStale || details.outdated ? <StaleNote /> : null}
      <progress value={done} max={total} aria-label={t('commands.bulk.progress', { done, total })} />
      <span data-testid="bulk-progress-text" className="text-sm">
        {t('commands.bulk.progress', { done, total })}
      </span>
      {details.error ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {problemText(details.error).title}
        </span>
      ) : null}
      <table className="text-sm">
        <thead>
          <tr>
            <th className="text-start">{t('commands.bulk.device')}</th>
            <th className="text-start">{t('commands.bulk.result')}</th>
          </tr>
        </thead>
        <tbody>
          {(details.data?.children ?? []).map((child) => (
            <tr key={child.deviceId} data-testid="bulk-row" data-device={child.deviceId}>
              <td>{names.get(child.deviceId) ?? child.deviceId}</td>
              <td>
                {child.commandId === null ? (
                  // Nobody has asked for it yet, or the node that should have is gone (CMD §10, missing children).
                  <span data-testid="bulk-unconfirmed" className="text-wp-text-muted">
                    {t('commands.bulk.unconfirmed')}
                  </span>
                ) : (
                  <CommandStatus item={undefined} state={child.state} />
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {group !== undefined && group.completedAt !== null && failedCount(group) > 0 ? (
        <button
          type="button"
          data-testid="bulk-retry"
          disabled={retry.isPending}
          onClick={prompt.start}
          className="self-start px-3 py-1 text-sm rounded border border-wp-border cursor-pointer"
        >
          {t('commands.bulk.retryFailed')}
        </button>
      ) : null}
      {prompt.element}
      {retry.error ? (
        <span role="alert" className="text-xs text-wp-state-alarm">
          {errorText(retry.error)}
        </span>
      ) : null}
    </div>
  );
}
