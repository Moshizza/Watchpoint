import { useQueryClient } from '@tanstack/react-query';
import { useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useLiveCollection } from '@watchpoint/live';
import { useMemo } from 'react';
import { keptQuery } from '../shared/keptQuery.ts';
import {
  decodeCommandGroupItem,
  decodeCommandItem,
  type AcceptedCommand,
  type AvailableCommand,
  type CommandGroupChild,
  type CommandGroupItem,
  type CommandItem,
} from './model.ts';

const availablePath = '/api/v1/devices/{id}/commands';

/** Commands the caller may run on a device, as the server confirms them (UIO §10.1, CMD `GET /devices/{id}/commands`). */
export function useAvailableCommands(deviceId: string | undefined) {
  return keptQuery(
    useApiQuery<AvailableCommand[]>(
      availablePath,
      { path: { id: deviceId } },
      { enabled: deviceId !== undefined, staleTime: 60_000 },
    ),
  );
}

/** Commands common to every selected device and batchable (UIO §10.1 bulk commands). */
export function commonBatchableCommands(perDevice: readonly (readonly AvailableCommand[])[]): AvailableCommand[] {
  const [first, ...rest] = perDevice;
  if (first === undefined) {
    return [];
  }
  return first
    .filter(
      (candidate) =>
        candidate.batchable &&
        rest.every((list) => list.some((other) => other.command === candidate.command && other.batchable)),
    )
    .map((candidate) => ({
      ...candidate,
      // Any device's need is asked for: the grants may differ from one device to another.
      byArgument: perDevice.flatMap((list) => list.find((c) => c.command === candidate.command)?.byArgument ?? []),
    }));
}

/** The body of `POST /api/v1/commands`. */
export interface CommandRequest {
  target: { deviceId: string } | { deviceIds: string[] };
  command: string;
  arguments?: Record<string, unknown>;
  reason?: string;
  stepUpToken?: string;
  clientCommandId: string;
}

export function useSendCommand() {
  return useApiMutation<AcceptedCommand>('POST', '/api/v1/commands');
}

export function useCancelCommand() {
  return useApiMutation<unknown>('POST', '/api/v1/commands/{id}/cancel');
}

export function useRetryGroup() {
  return useApiMutation<AcceptedCommand>('POST', '/api/v1/command-groups/{id}/retry');
}

/** Step-up proof for critical commands (IDN §10): exactly one of password or TOTP. */
export function useStepUp() {
  return useApiMutation<{ stepUpToken: string; expiresAt: string }>('POST', '/api/v1/auth/step-up');
}

/** One group with its children, refreshed by the caller when its live counters move. */
export function useCommandGroup(groupId: string | undefined) {
  return keptQuery(
    useApiQuery<{ id: string; command: string; children: CommandGroupChild[] }>(
      '/api/v1/command-groups/{id}',
      { path: { id: groupId } },
      { enabled: groupId !== undefined },
    ),
  );
}

export function useInvalidateCommandGroup() {
  const client = useQueryClient();
  return (groupId: string) =>
    client.invalidateQueries({ queryKey: ['/api/v1/command-groups/{id}', { path: { id: groupId } }] });
}

const byId = { key: (item: CommandItem) => item.id, decode: decodeCommandItem };

/**
 * The `commands` topic: the caller's own commands, or every command readable with `commands.viewAll` (UIO §10.2), or
 * those of the given devices. Newest first.
 */
export function useLiveCommands(scope: { mine: true } | { all: true } | { deviceIds: readonly string[] } | undefined) {
  const collection = useLiveCollection<CommandItem>('commands', scope, byId);
  const items = useMemo(
    () => [...collection.items.values()].sort((a, b) => b.requestedAt.localeCompare(a.requestedAt)),
    [collection.items],
  );
  return { items, byId: collection.items, ready: collection.ready };
}

/** The `commandGroups` topic for the given group ids. */
export function useLiveCommandGroups(ids: readonly string[]) {
  const filter = ids.length === 0 ? undefined : { ids: [...ids] };
  return useLiveCollection<CommandGroupItem>('commandGroups', filter, {
    key: (item) => item.id,
    decode: decodeCommandGroupItem,
  });
}

/** The `approvals` topic: commands waiting for the caller's approval (four-eyes). */
export function useLiveApprovals(enabled: boolean) {
  return useLiveCollection<CommandItem>('approvals', enabled ? {} : undefined, {
    ...byId,
    removes: (item) => item.state !== 'awaitingApproval',
  });
}
