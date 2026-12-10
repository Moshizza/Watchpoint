import { useApiClient } from '@watchpoint/api-client/react';
import { ProblemToast } from '@watchpoint/ui';
import { useCallback } from 'react';
import { useAcknowledgeMany, useAlarmAction, type AlarmDetail } from './hooks.ts';
import { useAlarmText } from './text.ts';

interface Problem {
  code: string;
  args?: Readonly<Record<string, unknown>>;
}

const isProblem = (error: unknown): error is Problem =>
  error !== null && typeof error === 'object' && typeof (error as Problem).code === 'string';

/**
 * Acknowledging from the console (UIO §7): one alarm, several, or the next most urgent. A conflict ("already
 * acknowledged") is a toast naming who did it; the list itself follows the server through the live topic.
 */
export function useAcknowledge() {
  const api = useApiClient();
  const { t, errorText } = useAlarmText();
  const one = useAlarmAction('acknowledge');
  const many = useAcknowledgeMany();

  const whoAcknowledged = useCallback(
    async (id: string) => {
      const get = api.GET as unknown as (path: string, init: unknown) => Promise<{ data?: unknown }>;
      const detail = (await get('/api/v1/alarms/{id}', { params: { path: { id } } })).data as AlarmDetail | undefined;
      const by = detail?.alarm.acknowledgedBy;
      if (by == null) {
        return t('alarms.toast.someoneElse');
      }
      const user = (await get('/api/v1/users/{id}', { params: { path: { id: by } } }).catch(() => ({}))) as {
        data?: { displayName?: string | null; login?: string };
      };
      return user.data?.displayName ?? user.data?.login ?? t('alarms.toast.someoneElse');
    },
    [api, t],
  );

  const conflict = useCallback(
    async (id: string, error: unknown) => {
      if (isProblem(error) && error.code === 'alarms.already_acknowledged') {
        ProblemToast.error(t('alarms.toast.alreadyAcknowledged', { name: await whoAcknowledged(id) }));
      } else {
        ProblemToast.error(isProblem(error) ? errorText(error) : String(error));
      }
    },
    [t, errorText, whoAcknowledged],
  );

  const acknowledge = useCallback(
    async (id: string) => {
      try {
        await one.mutateAsync({ params: { path: { id } } });
        ProblemToast.success(t('alarms.toast.acknowledged'));
        return true;
      } catch (error) {
        await conflict(id, error);
        return false;
      }
    },
    [one, t, conflict],
  );

  const acknowledgeMany = useCallback(
    async (ids: readonly string[]) => {
      if (ids.length === 1 && ids[0] !== undefined) {
        return acknowledge(ids[0]);
      }
      try {
        const { results } = await many.mutateAsync({ body: { ids } });
        const failed = results.filter((r) => !r.ok);
        if (failed.length === 0) {
          ProblemToast.success(t('alarms.toast.acknowledgedMany', { count: results.length }));
        } else if (failed.length === 1 && failed[0] !== undefined) {
          await conflict(failed[0].id, failed[0].error);
        } else {
          ProblemToast.error(t('alarms.toast.failed', { count: failed.length }));
        }
        return failed.length === 0;
      } catch (error) {
        ProblemToast.error(isProblem(error) ? errorText(error) : String(error));
        return false;
      }
    },
    [many, acknowledge, conflict, t, errorText],
  );

  return { acknowledge, acknowledgeMany, pending: one.isPending || many.isPending };
}
