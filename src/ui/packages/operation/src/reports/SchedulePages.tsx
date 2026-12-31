import { ApiError } from '@watchpoint/api-client';
import { ConfirmDialog } from '@watchpoint/ui';
import { useId, useState, type ReactNode } from 'react';
import { useParams } from 'react-router';
import { useSession } from '../auth/useSession.ts';
import { usePermissions } from '../permissions/permissions.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useTabs } from '../shell/tabs.tsx';
import { FormatChoice } from './FormatChoice.tsx';
import {
  useCalendarNames,
  useDeleteSchedule,
  useExportFolders,
  useRecipientNames,
  useRecipientSearch,
  useRunNow,
  useSaveSchedule,
  useSchedule,
  useScheduleRuns,
  useSchedules,
  useTemplate,
} from './hooks.ts';
import {
  defaultsOf,
  givenParameters,
  missingParameters,
  readTrigger,
  writeTrigger,
  type Parameters,
  type ReportFormat,
  type ReportSchedule,
  type ReportTemplate,
  type ScheduleExport,
  type ScheduleFields,
  type ScheduleTrigger,
  type TriggerForm,
} from './model.ts';
import { CalendarSelect, ParameterForm } from './ParameterForm.tsx';
import { button, input, Loaded, primary, Problem, ReportsFrame } from './parts.tsx';
import { reportPermissions } from './permissions.ts';
import { PickMany } from './PickMany.tsx';
import { RunTable, useTemplateName } from './RunPages.tsx';
import { useReportText } from './text.ts';

/** The most users and contacts of one schedule (RPT §8). */
const maxRecipients = 20;

/** Says when a schedule makes its report. */
function useWhen(): (trigger: ScheduleTrigger) => string {
  const { t, culture, name } = useReportText();
  const calendars = useCalendarNames().data?.items ?? [];
  const calendarName = (key: string) => {
    const calendar = calendars.find((c) => c.key === key);
    return calendar === undefined ? key : name(calendar.name);
  };
  return (trigger) => {
    const form = readTrigger(trigger);
    switch (form.kind) {
      case 'daily':
        return t('reportPages.when.daily', { time: form.time });
      case 'weekly':
        return t('reportPages.when.weekly', {
          time: form.time,
          days: form.days.map((day) => weekday(day, culture, 'short')).join(', '),
        });
      case 'monthly':
        return t('reportPages.when.monthly', { time: form.time, day: String(form.day) });
      case 'calendar':
        return t(`reportPages.when.${form.edge}`, { calendar: calendarName(form.calendar) });
      default:
        return form.expression;
    }
  };
}

/** The name of a day of the week; 0 is Sunday. */
function weekday(day: number, culture: string, style: 'short' | 'long'): string {
  return new Intl.DateTimeFormat(culture, { weekday: style, timeZone: 'UTC' }).format(
    new Date(Date.UTC(2026, 1, 1 + day)),
  );
}

/** `/reports/schedules`: the own schedules, or with the right to manage them those of everybody. */
export function SchedulesPage() {
  const { t, time, problem } = useReportText();
  const permissions = usePermissions();
  const canManage = permissions.has(reportPermissions.manage);
  const [all, setAll] = useState(false);
  const schedules = useSchedules(all && canManage);
  const templateName = useTemplateName();
  const when = useWhen();
  const owners = useRecipientNames(schedules.data?.items.map((s) => s.owner) ?? [], all && canManage).data?.items;
  return (
    <ReportsFrame active="schedules" title={t('reportPages.schedules.title')}>
      <p className="text-sm text-wp-text-muted">{t('reportPages.schedules.hint')}</p>
      {canManage ? (
        <label className="flex items-center gap-2 text-sm">
          <input type="checkbox" checked={all} onChange={(e) => setAll(e.target.checked)} />
          {t('reportPages.schedules.all')}
        </label>
      ) : null}
      <Loaded query={schedules}>
        {({ items }) =>
          items.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('reportPages.schedules.none')}</p>
          ) : (
            <table className="w-full text-start text-sm" data-testid="report-schedules">
              <thead>
                <tr className="border-b border-wp-border text-xs">
                  <th className="p-1 text-start">{t('reportPages.schedules.name')}</th>
                  <th className="p-1 text-start">{t('reportPages.runs.report')}</th>
                  <th className="p-1 text-start">{t('reportPages.schedules.when')}</th>
                  <th className="p-1 text-start">{t('reportPages.schedules.next')}</th>
                  {all ? <th className="p-1 text-start">{t('reportPages.schedules.owner')}</th> : null}
                </tr>
              </thead>
              <tbody>
                {items.map((schedule) => (
                  <tr key={schedule.id} className="border-b border-wp-border align-top" data-testid="report-schedule">
                    <td className="p-1">
                      <TabLink to={`/reports/schedules/${schedule.id}`} className="underline">
                        {schedule.name}
                      </TabLink>
                      {schedule.problemCode == null ? null : <Problem>{problem(schedule.problemCode)}</Problem>}
                    </td>
                    <td className="p-1">{templateName(schedule.template)}</td>
                    <td className="p-1">{when(schedule.trigger)}</td>
                    <td className="p-1">
                      {schedule.enabled ? time(schedule.nextRunAt, schedule.timeZone) : t('reportPages.schedules.off')}
                    </td>
                    {all ? (
                      <td className="p-1">
                        {owners?.find((o) => o.id === schedule.owner)?.name ?? t('reportPages.unknown')}
                      </td>
                    ) : null}
                  </tr>
                ))}
              </tbody>
            </table>
          )
        }
      </Loaded>
    </ReportsFrame>
  );
}

/** `/reports/schedules/new/:key`: a schedule for a report. */
export function NewSchedulePage() {
  const { key = '' } = useParams();
  const { t, name } = useReportText();
  const { navigate } = useTabs();
  const template = useTemplate(key);
  return (
    <ReportsFrame active="schedules" title={t('reportPages.schedules.add')}>
      <Loaded query={template}>
        {(data) => (
          <ScheduleForm
            key={data.key}
            template={data}
            initialName={name(data.name)}
            onSaved={(saved) => navigate(`/reports/schedules/${saved.id}`, { replace: true })}
          />
        )}
      </Loaded>
    </ReportsFrame>
  );
}

/** `/reports/schedules/:id`: one schedule, its form and what it made. */
export function SchedulePage() {
  const { id = '' } = useParams();
  const { t } = useReportText();
  const schedule = useSchedule(id);
  return (
    <ReportsFrame active="schedules" title={schedule.data?.name ?? t('reportPages.schedules.title')}>
      <Loaded query={schedule}>{(data) => <ScheduleDetails schedule={data} />}</Loaded>
    </ReportsFrame>
  );
}

function ScheduleDetails({ schedule }: { schedule: ReportSchedule }) {
  const { t, time, problem, errorText } = useReportText();
  const { navigate } = useTabs();
  const template = useTemplate(schedule.template);
  const permissions = usePermissions();
  const canManage = permissions.has(reportPermissions.manage);
  const runs = useScheduleRuns(schedule.id);
  const now = useRunNow();
  const remove = useDeleteSchedule();
  const [asking, setAsking] = useState(false);
  // Raised to fill the form again with what somebody else saved.
  const [generation, setGeneration] = useState(0);
  const me = useSession()?.user?.id;
  const names = useRecipientNames(
    [schedule.owner, ...schedule.recipients, ...(runs.data?.items.map((r) => r.reader) ?? [])],
    canManage,
  ).data?.items;
  const nameOf = (id: string) =>
    names?.find((n) => n.id === id)?.name ?? (id === me ? t('reportPages.schedules.me') : t('reportPages.unknown'));
  const failure = now.error ?? remove.error;
  return (
    <>
      {schedule.problemCode == null ? null : <Problem>{problem(schedule.problemCode)}</Problem>}
      <p className="text-sm">
        {schedule.enabled
          ? t('reportPages.schedules.nextAt', { time: time(schedule.nextRunAt, schedule.timeZone) })
          : t('reportPages.schedules.off')}{' '}
        {t('reportPages.schedules.ownedBy', { name: nameOf(schedule.owner) })}
      </p>
      <div className="flex flex-wrap gap-2">
        <button type="button" className={button} disabled={now.isPending} onClick={() => now.mutate(schedule.id)}>
          {t('reportPages.schedules.runNow')}
        </button>
        <button type="button" className={button} disabled={remove.isPending} onClick={() => setAsking(true)}>
          {t('reportPages.schedules.delete')}
        </button>
      </div>
      {failure ? <Problem>{errorText(failure)}</Problem> : null}
      <ConfirmDialog
        open={asking}
        onOpenChange={setAsking}
        isDestructive
        title={t('reportPages.schedules.deleteTitle', { name: schedule.name })}
        description={t('reportPages.schedules.deleteText')}
        confirmLabel={t('reportPages.schedules.delete')}
        onConfirm={() =>
          remove.mutate(schedule.id, { onSuccess: () => navigate('/reports/schedules', { replace: true }) })
        }
      />
      <Loaded query={template}>
        {(data) => (
          <ScheduleForm
            key={generation}
            template={data}
            before={schedule}
            onReadAgain={() => setGeneration(generation + 1)}
          />
        )}
      </Loaded>
      <h2 className="font-medium">{t('reportPages.schedules.made')}</h2>
      <Loaded query={runs}>
        {({ items }) =>
          items.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('reportPages.runs.none')}</p>
          ) : (
            <RunTable runs={items} readerName={nameOf} />
          )
        }
      </Loaded>
    </>
  );
}

function TriggerFields(props: { value: TriggerForm; onChange: (value: TriggerForm) => void }) {
  const { t, culture } = useReportText();
  const id = useId();
  const { value } = props;
  const set = (patch: Partial<TriggerForm>) => props.onChange({ ...value, ...patch });
  const labelled = (name: string, field: ReactNode) => (
    <div className="flex flex-col gap-1">
      <label htmlFor={`${id}-${name}`} className="text-xs">
        {t(`reportPages.when.${name}Label`)}
      </label>
      {field}
    </div>
  );
  return (
    <div className="flex flex-wrap items-end gap-3" data-testid="report-trigger">
      {labelled(
        'kind',
        <select
          id={`${id}-kind`}
          className={input}
          value={value.kind}
          onChange={(e) => set({ kind: e.target.value as TriggerForm['kind'] })}
        >
          {(['daily', 'weekly', 'monthly', 'calendar', 'cron'] as const).map((kind) => (
            <option key={kind} value={kind}>
              {t(`reportPages.when.kind.${kind}`)}
            </option>
          ))}
        </select>,
      )}
      {value.kind === 'weekly' ? (
        <fieldset className="flex flex-wrap gap-2">
          <legend className="text-xs">{t('reportPages.when.daysLabel')}</legend>
          {[1, 2, 3, 4, 5, 6, 0].map((day) => (
            <label key={day} className="flex items-center gap-1 text-sm">
              <input
                type="checkbox"
                checked={value.days.includes(day)}
                onChange={(e) =>
                  set({ days: e.target.checked ? [...value.days, day] : value.days.filter((d) => d !== day) })
                }
              />
              {weekday(day, culture, 'long')}
            </label>
          ))}
        </fieldset>
      ) : null}
      {value.kind === 'monthly'
        ? labelled(
            'day',
            <select
              id={`${id}-day`}
              className={input}
              value={value.day}
              onChange={(e) => set({ day: Number(e.target.value) })}
            >
              {/* A later day does not come in every month. */}
              {Array.from({ length: Math.max(28, value.day) }, (_, i) => i + 1).map((day) => (
                <option key={day} value={day}>
                  {day}
                </option>
              ))}
            </select>,
          )
        : null}
      {value.kind === 'daily' || value.kind === 'weekly' || value.kind === 'monthly'
        ? labelled(
            'time',
            <input
              id={`${id}-time`}
              type="time"
              className={input}
              value={value.time}
              onChange={(e) => set({ time: e.target.value })}
            />,
          )
        : null}
      {value.kind === 'calendar' ? (
        <>
          {labelled(
            'calendar',
            <CalendarSelect id={`${id}-calendar`} value={value.calendar} onChange={(calendar) => set({ calendar })} />,
          )}
          {labelled(
            'edge',
            <select
              id={`${id}-edge`}
              className={input}
              value={value.edge}
              onChange={(e) => set({ edge: e.target.value as 'start' | 'end' })}
            >
              <option value="end">{t('reportPages.when.edgeEnd')}</option>
              <option value="start">{t('reportPages.when.edgeStart')}</option>
            </select>,
          )}
        </>
      ) : null}
      {value.kind === 'cron'
        ? labelled(
            'cron',
            <input
              id={`${id}-cron`}
              className={`${input} font-mono`}
              value={value.expression}
              onChange={(e) => set({ expression: e.target.value })}
            />,
          )
        : null}
    </div>
  );
}

/** The time zones to choose, with the one that is set. */
function zones(current: string): string[] {
  const known = Intl.supportedValuesOf('timeZone');
  return known.includes(current) || current === '' ? known : [current, ...known];
}

/** What the names of the files are made of when nothing else is chosen. */
const defaultPattern = '{schedule} {date}';

/** The folder of the node the report is written to, and how its files are called (RPT §8.4). */
function ExportFields(props: { value: ScheduleExport | undefined; onChange: (value?: ScheduleExport) => void }) {
  const { t, problem } = useReportText();
  const id = useId();
  const folders = useExportFolders(true).data?.items;
  const { value } = props;
  if (folders === undefined || (folders.length === 0 && value === undefined)) {
    return null;
  }
  // One that is not in the settings any more stays until another is chosen.
  const known = folders.some((f) => f.name === value?.folder) || value === undefined;
  const wrong = folders.find((f) => f.name === value?.folder)?.problemCode;
  return (
    <div className="flex max-w-md flex-col gap-1" data-testid="report-export">
      <label htmlFor={`${id}-folder`} className="text-xs">
        {t('reportPages.schedules.folder')}
      </label>
      <select
        id={`${id}-folder`}
        className={input}
        value={value?.folder ?? ''}
        onChange={(e) =>
          props.onChange(
            e.target.value === ''
              ? undefined
              : { folder: e.target.value, pattern: value?.pattern ?? defaultPattern },
          )
        }
      >
        <option value="">{t('reportPages.schedules.noFolder')}</option>
        {[...folders.map((f) => f.name), ...(known ? [] : [value.folder])].map((name) => (
          <option key={name} value={name}>
            {name}
          </option>
        ))}
      </select>
      {value === undefined ? null : (
        <>
          {wrong == null ? null : <Problem>{problem(wrong)}</Problem>}
          <label htmlFor={`${id}-pattern`} className="text-xs">
            {t('reportPages.schedules.pattern')}
          </label>
          <input
            id={`${id}-pattern`}
            className={input}
            dir="ltr"
            maxLength={100}
            value={value.pattern}
            onChange={(e) => props.onChange({ ...value, pattern: e.target.value })}
          />
          <p className="text-xs text-wp-text-muted">
            {t('reportPages.schedules.patternNote', {
              schedule: '{schedule}',
              template: '{template}',
              date: '{date}',
              time: '{time}',
            })}
          </p>
          <p className="text-sm text-wp-text-muted">{t('reportPages.schedules.folderNote')}</p>
        </>
      )}
    </div>
  );
}

function ScheduleForm(props: {
  template: ReportTemplate;
  before?: ReportSchedule;
  initialName?: string;
  onSaved?: (saved: ReportSchedule) => void;
  onReadAgain?: () => void;
}) {
  const { t, errorText, name } = useReportText();
  const { template } = props;
  // The version the form was filled with: what somebody else saved meanwhile is not overwritten.
  const [before, setBefore] = useState(props.before);
  const id = useId();
  const permissions = usePermissions();
  const canManage = permissions.has(reportPermissions.manage);
  const me = useSession()?.user?.id;
  const save = useSaveSchedule();
  const [title, setTitle] = useState(before?.name ?? props.initialName ?? '');
  const [parameters, setParameters] = useState<Parameters>(() => before?.parameters ?? defaultsOf(template));
  const [trigger, setTrigger] = useState<TriggerForm>(() => readTrigger(before?.trigger));
  const [formats, setFormats] = useState<ReportFormat[]>(before?.formats ?? ['html']);
  const [timeZone, setTimeZone] = useState(before?.timeZone ?? '');
  const [recipients, setRecipients] = useState<string[]>(before?.recipients ?? (me === undefined ? [] : [me]));
  const [contacts, setContacts] = useState<string[]>(before?.contacts ?? []);
  const [attach, setAttach] = useState(before?.attach ?? false);
  const [folder, setFolder] = useState<ScheduleExport | undefined>(before?.export ?? undefined);
  const [enabled, setEnabled] = useState(before?.enabled ?? true);
  const [text, setText] = useState('');
  const search = useRecipientSearch(text, canManage);
  const chosen = useRecipientNames([...recipients, ...contacts], canManage).data?.items ?? [];
  const found = search.data?.items ?? [];
  const missing = missingParameters(template, parameters);
  const when = writeTrigger(trigger);
  const nobody = canManage && recipients.length + contacts.length === 0 && folder === undefined;
  const kindOf = (kind: 'user' | 'contact') => (kind === 'contact' ? t('reportPages.schedules.contact') : undefined);
  const named = (person: string) => {
    const known = [...chosen, ...found].find((r) => r.id === person);
    return {
      id: person,
      name: known?.name ?? (person === me ? t('reportPages.schedules.me') : t('reportPages.unknown')),
      note: contacts.includes(person) ? kindOf('contact') : undefined,
    };
  };
  const send = () => {
    if (when === undefined) {
      return;
    }
    const fields: ScheduleFields = {
      name: title.trim(),
      template: template.key,
      parameters: givenParameters(parameters),
      trigger: when,
      formats,
      enabled,
      attach,
      ...(timeZone === '' ? {} : { timeZone }),
      ...(before?.culture == null ? {} : { culture: before.culture }),
      // Without the right to choose people the server takes the caller.
      ...(canManage
        ? { recipients, contacts, ...(folder === undefined ? {} : { export: folder }) }
        : before === undefined ? {} : { recipients: before.recipients }),
    };
    save.mutate(
      { fields, before },
      {
        onSuccess: (saved) => {
          setBefore((read) => (read === undefined ? read : saved));
          props.onSaved?.(saved);
        },
      },
    );
  };
  const fieldErrors = save.error instanceof ApiError ? save.error.fieldErrors : [];
  const conflict = save.error instanceof ApiError && save.error.code === 'common.version.conflict';
  return (
    <form
      className="flex flex-col gap-4 rounded border border-wp-border p-3"
      data-testid="report-schedule-form"
      onSubmit={(event) => {
        event.preventDefault();
        send();
      }}
    >
      <p className="text-sm">{name(template.name)}</p>
      <div className="flex max-w-md flex-col gap-1">
        <label htmlFor={`${id}-name`} className="text-xs">
          {t('reportPages.schedules.name')}
        </label>
        <input
          id={`${id}-name`}
          className={input}
          maxLength={100}
          value={title}
          onChange={(e) => setTitle(e.target.value)}
        />
      </div>
      <TriggerFields value={trigger} onChange={setTrigger} />
      <div className="flex max-w-md flex-col gap-1">
        <label htmlFor={`${id}-zone`} className="text-xs">
          {t('reportPages.schedules.timeZone')}
        </label>
        <select id={`${id}-zone`} className={input} value={timeZone} onChange={(e) => setTimeZone(e.target.value)}>
          {before === undefined ? <option value="">{t('reportPages.schedules.myTimeZone')}</option> : null}
          {zones(timeZone).map((zone) => (
            <option key={zone} value={zone}>
              {zone}
            </option>
          ))}
        </select>
      </div>
      <ParameterForm template={template} value={parameters} dates={false} onChange={setParameters} />
      <FormatChoice value={formats} onChange={setFormats} />
      {canManage ? (
        <PickMany
          label={t('reportPages.schedules.recipients')}
          testId="report-recipients"
          chosen={[...recipients, ...contacts].map(named)}
          more={search.data?.nextCursor != null}
          found={found.map((r) => ({
            id: r.id,
            name: r.name,
            note: r.kind === 'contact' && r.hasEmail !== true ? t('reportPages.schedules.noEmail') : kindOf(r.kind),
            disabled: r.kind === 'contact' && r.hasEmail !== true,
          }))}
          text={text}
          onText={setText}
          onAdd={(person) => {
            if (found.find((r) => r.id === person)?.kind === 'contact') {
              setContacts([...contacts, person]);
            } else {
              setRecipients([...recipients, person]);
            }
          }}
          onRemove={(person) => {
            setRecipients(recipients.filter((r) => r !== person));
            setContacts(contacts.filter((c) => c !== person));
          }}
          none={t('reportPages.schedules.nobody')}
          max={maxRecipients}
        />
      ) : null}
      {contacts.length === 0 ? null : (
        <p className="text-sm text-wp-text-muted">{t('reportPages.schedules.contactNote')}</p>
      )}
      <div>
        <label className="flex items-center gap-2 text-sm">
          <input type="checkbox" checked={attach} onChange={(e) => setAttach(e.target.checked)} />
          {t('reportPages.schedules.attach')}
        </label>
        <p className="text-xs text-wp-text-muted">{t('reportPages.schedules.attachNote')}</p>
      </div>
      {canManage ? <ExportFields value={folder} onChange={setFolder} /> : null}
      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />
        {t('reportPages.schedules.enabled')}
      </label>
      {before !== undefined && me !== undefined && before.owner !== me ? (
        <p className="text-sm">{t('reportPages.schedules.takeOver')}</p>
      ) : null}
      <div className="flex items-center gap-3">
        <button
          type="submit"
          className={primary}
          disabled={
            save.isPending ||
            title.trim() === '' ||
            when === undefined ||
            formats.length === 0 ||
            missing.length > 0 ||
            nobody
          }
        >
          {t('reportPages.save')}
        </button>
        {save.isSuccess ? (
          <span role="status" className="text-sm">
            {t('reportPages.saved')}
          </span>
        ) : null}
      </div>
      {save.error === null ? null : (
        <Problem>
          {[errorText(save.error), ...fieldErrors.map((f) => errorText({ code: f.code, args: f.args }))].join(' ')}
        </Problem>
      )}
      {conflict ? (
        <button type="button" className={`${button} self-start`} onClick={() => props.onReadAgain?.()}>
          {t('reportPages.schedules.readAgain')}
        </button>
      ) : null}
    </form>
  );
}
