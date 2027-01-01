import { useCulture, useT } from '@watchpoint/i18n';
import { localize } from '@watchpoint/model';
import { MessageCircleQuestion } from 'lucide-react';
import { useId, useRef, useState, type ReactNode } from 'react';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { useErrorText } from '../shared/errors.ts';
import { useDeviceNames } from '../shared/queries.ts';
import { useSiteTime } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { TabLink } from '../shell/TabLink.tsx';
import { useTabs } from '../shell/tabs.tsx';
import { useAnswer, useFollowTasks, useTasks } from './hooks.ts';
import type { AutomationTask } from './model.ts';

/** Keeps the questions up to date for the whole signed-in shell, for those who may answer. */
export function TasksProvider({ children }: { children: ReactNode }) {
  useFollowTasks(usePermissions().has(operationPermissions.automationsAnswer));
  return children;
}

/** The top bar: how many questions wait for this person. Nothing while there is none. */
export function TasksBadge() {
  const t = useT('app');
  const mayAnswer = usePermissions().has(operationPermissions.automationsAnswer);
  const count = useTasks(mayAnswer).data?.length ?? 0;
  return (
    <div role="status">
      {mayAnswer && count > 0 ? (
        <TabLink
          to="/automations"
          className="flex min-h-8 items-center gap-2 rounded-button border border-wp-state-warning bg-wp-state-warning-bg px-3 text-sm font-semibold text-wp-state-warning-fg"
        >
          <MessageCircleQuestion aria-hidden size={16} />
          {t('automations.tasks.waiting', { count })}
        </TabLink>
      ) : null}
    </div>
  );
}

/**
 * A question that waits comes up before anything else (UIO §9.2) and stays until it is answered or over. Where the questions are answered it would only cover them.
 */
export function TasksPopup() {
  const t = useT('app');
  const { culture } = useCulture();
  const tasks = useTasks(usePermissions().has(operationPermissions.automationsAnswer)).data ?? [];
  const { currentPath } = useTabs();
  const first = tasks[0];
  return first === undefined || /^\/automations(\?|$)/u.test(currentPath) ? null : (
    <TabLink
      to="/automations"
      className="flex items-start gap-2 rounded border border-wp-border bg-wp-state-warning-bg p-3 text-sm text-wp-state-warning-fg shadow-lg"
    >
      <MessageCircleQuestion aria-hidden size={16} className="mt-0.5 shrink-0" />
      <span className="flex min-w-0 flex-col">
        <span dir="auto">{t('automations.tasks.asks', { text: localize(first.text, culture) })}</span>
        {tasks.length === 1 ? null : (
          <span className="text-xs">{t('automations.tasks.more', { count: tasks.length - 1 })}</span>
        )}
      </span>
    </TabLink>
  );
}

const button = 'rounded border border-wp-border px-3 py-1 text-sm disabled:opacity-50';

function Task({ task, deviceName }: { task: AutomationTask; deviceName: string | undefined }) {
  const t = useT('app');
  const { culture } = useCulture();
  const time = useSiteTime();
  const errorText = useErrorText();
  const answer = useAnswer();
  const inputId = useId();
  const [text, setText] = useState('');
  // Two clicks can come before the buttons are drawn as disabled.
  const sending = useRef(false);
  const send = (value: string) => {
    if (sending.current) {
      return;
    }
    sending.current = true;
    answer.mutate(
      { params: { path: { run: task.run, number: task.number } }, body: { answer: value } },
      {
        onError: () => {
          sending.current = false;
        },
      },
    );
  };
  // Until the list is read again the answer stands; a second press would only be refused.
  const done = answer.isPending || answer.isSuccess;
  const choices =
    task.kind === 'confirm'
      ? (['yes', 'no'] as const).map((key) => ({ key, label: t(`automations.tasks.${key}`) }))
      : task.options.map((option) => ({ key: option.key, label: localize(option.label, culture) }));
  return (
    <li data-testid="automation-task" className="flex flex-col gap-2 rounded border border-wp-border p-3">
      <p className="font-medium" dir="auto">
        {localize(task.text, culture)}
      </p>
      <p className="flex flex-wrap gap-x-3 text-xs text-wp-text-muted">
        <TabLink to={`/automations/runs/${task.run}`} className="underline">
          {localize(task.automationName, culture)}
        </TabLink>
        {task.deviceId === null ? null : (
          <TabLink to={`/devices/${task.deviceId}`} className="underline">
            {deviceName ?? t('automations.device')}
          </TabLink>
        )}
        {task.alarmId === null ? null : (
          <TabLink to={`/alarms/${task.alarmId}`} className="underline">
            {t('automations.alarm')}
          </TabLink>
        )}
        <span>{t('automations.tasks.until', { time: time(task.until) })}</span>
      </p>
      {task.kind === 'text' ? (
        <form
          className="flex flex-wrap items-end gap-2"
          onSubmit={(event) => {
            event.preventDefault();
            send(text);
          }}
        >
          <label htmlFor={inputId} className="flex flex-1 flex-col gap-1 text-sm">
            {t('automations.tasks.answer')}
            <input
              id={inputId}
              dir="auto"
              value={text}
              onChange={(event) => {
                setText(event.target.value);
              }}
              className="rounded border border-wp-border bg-wp-bg px-2 py-1"
            />
          </label>
          <button type="submit" className={button} disabled={done || text.trim() === ''}>
            {t('automations.tasks.send')}
          </button>
        </form>
      ) : (
        <div className="flex flex-wrap gap-2">
          {choices.map(({ key, label }) => (
            <button
              key={key}
              type="button"
              className={button}
              disabled={done}
              onClick={() => {
                send(key);
              }}
            >
              {label}
            </button>
          ))}
        </div>
      )}
      {answer.error === null ? null : (
        <p role="alert" className="text-sm text-wp-state-alarm-fg">
          {errorText(answer.error).fields[0]?.message ?? errorText(answer.error).title}
        </p>
      )}
    </li>
  );
}

/** The questions that automations ask this person (spec AUT §7.4, §10), the most urgent first. */
export function TasksInbox() {
  const t = useT('app');
  const errorText = useErrorText();
  const tasks = useTasks(true);
  const names = useDeviceNames((tasks.data ?? []).flatMap((task) => (task.deviceId === null ? [] : [task.deviceId])));
  const title = useId();
  return (
    <section aria-labelledby={title} className="flex flex-col gap-2">
      <h2 id={title} className="font-semibold">
        {t('automations.tasks.title')}
      </h2>
      {tasks.outdated ? <StaleNote /> : null}
      {tasks.error === null ? null : <p role="alert">{errorText(tasks.error).title}</p>}
      {tasks.data?.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('automations.tasks.none')}</p>
      ) : (
        <ul className="flex flex-col gap-2">
          {tasks.data?.map((task) => (
            <Task
              key={`${task.run}/${String(task.number)}`}
              task={task}
              deviceName={task.deviceId === null ? undefined : names(task.deviceId)}
            />
          ))}
        </ul>
      )}
    </section>
  );
}
