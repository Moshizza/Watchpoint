import { useMutation } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { StepUpDialog, useOperation } from '@watchpoint/operation';
import { useState } from 'react';
import { useParams } from 'react-router';
import { DurationField } from '../alarms/alarmFields.tsx';
import { useExpressionText } from '../alarms/queries.ts';
import { MultiPick } from '../alarms/ScopeBuilder.tsx';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { useLocationRecords, useSiteRecord } from '../registry/queries.ts';
import { fieldClass } from '../registry/fields.tsx';
import type { Coordinates } from '../registry/registryApi.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { usePermission } from '../shared/usePermission.ts';
import type { AutomationDocument } from './automationTypes.ts';
import { ChoicePart, isMembers, NumberPart, PartField, TextPart, textOf, WordsPart, type Members } from './parts.tsx';
import { useAutomationRecords, useCommands } from './queries.ts';
import { cronOf, dailyOf, offsetOf, weekdays } from './schedule.ts';
import { commandText } from './stepForms.tsx';

interface TriggerPartProps {
  parts: EditorParts;
  document: AutomationDocument;
  trigger: Members;
  change(trigger: Members): void;
  /** Sets one member; an empty one is left out. */
  set(name: string, value: unknown): void;
}

const outcomes = [
  'succeeded',
  'verified',
  'failed',
  'timedOut',
  'unverified',
  'rejected',
  'expired',
  'cancelled',
] as const;

/** The commands whose end starts it, and how they ended (AUT §4.1). */
export function CommandResultForm(props: TriggerPartProps) {
  const t = useT('app');
  const text = useExpressionText();
  const { parts, trigger, change } = props;
  const chosen = Array.isArray(trigger['commands']) ? (trigger['commands'] as string[]) : [];
  const known = useCommands().map((command) => command.path);
  return (
    <>
      <MultiPick
        legend={t('config.automations.trigger.commands')}
        testId="trigger-commands"
        options={[...new Set([...known, ...chosen])].map((path) => {
          const name = commandText(text, path);
          return { id: path, label: name === path ? path : `${name} (${path})` };
        })}
        value={chosen}
        onChange={(commands) => {
          change({ ...trigger, commands });
        }}
      />
      <FieldProblems messages={parts.messagesUnder('/trigger/commands')} />
      <WordsPart
        label={t('config.automations.trigger.outcomes')}
        pointer="/trigger/outcomes"
        parts={parts}
        value={trigger['outcomes']}
        options={outcomes.map((value) => ({ value, label: t(`config.automations.trigger.outcomeNames.${value}`) }))}
        onChange={(next) => {
          change({ ...trigger, outcomes: next });
        }}
      />
    </>
  );
}

/** Where the automation is: the coordinates of its place, else of the nearest place around it, else of the site (REG §4). */
function useCoordinates(document: AutomationDocument): Coordinates | undefined {
  const places = useLocationRecords().data ?? [];
  const site = useSiteRecord().data;
  for (
    let place = places.find((candidate) => candidate.id === document['location']);
    place !== undefined;
    place = places.find((candidate) => candidate.id === place?.parentId)
  ) {
    if (place.coordinates != null) {
      return place.coordinates;
    }
  }
  return site?.coordinates ?? undefined;
}

type When = 'daily' | 'cron' | 'calendar' | 'sun';

/** The times that start it (AUT §6): a time of the day, a calendar, the sun, or cron for everything else. */
export function ScheduleForm(props: TriggerPartProps) {
  const t = useT('app');
  const { parts, document, trigger, change } = props;
  const here = useCoordinates(document);
  const cron = textOf(trigger['cron']);
  const daily = dailyOf(cron);
  const [byHand, setByHand] = useState(false);
  const stored = textOf(trigger['when']);
  const when = stored === 'cron' ? (daily === undefined || byHand ? 'cron' : 'daily') : stored;
  const point = here === undefined ? {} : { latitude: here.latitude, longitude: here.longitude };
  const start = (next: When): Members => {
    switch (next) {
      case 'daily':
      case 'cron':
        return { when: 'cron', cron: cron === '' || (next === 'daily' && daily === undefined) ? '0 8 * * *' : cron };
      case 'calendar':
        return { when: 'calendar', calendar: '', edge: 'start' };
      case 'sun':
        return { when: 'sun', event: 'sunset', ...point };
    }
  };
  return (
    <>
      <ChoicePart
        label={t('config.automations.schedule.when')}
        pointer="/trigger/when"
        parts={parts}
        value={when}
        options={(['daily', 'calendar', 'sun', 'cron'] as const).map((value) => ({
          value,
          label: t(`config.automations.schedule.whens.${value}`),
        }))}
        onChange={(next) => {
          setByHand(next === 'cron');
          change({ kind: 'schedule', ...start(next as When) });
        }}
      />
      {when === 'daily' && daily !== undefined ? (
        <DailyForm
          parts={parts}
          cron={cron}
          onChange={(next) => {
            change({ ...trigger, cron: next });
          }}
        />
      ) : null}
      {when === 'cron' ? (
        <TextPart
          label={t('config.automations.schedule.cron')}
          pointer="/trigger/cron"
          parts={parts}
          ltr
          value={cron}
          hint={t('config.automations.schedule.cronHint')}
          onChange={(value) => {
            change({ ...trigger, cron: value });
          }}
        />
      ) : null}
      {when === 'daily' || when === 'cron' ? (
        <p className="text-xs text-wp-text-muted">{t('config.automations.schedule.zone')}</p>
      ) : null}
      {when === 'calendar' ? (
        <>
          <TextPart
            label={t('config.automations.schedule.calendar')}
            pointer="/trigger/calendar"
            parts={parts}
            ltr
            value={trigger['calendar']}
            hint={t('config.automations.schedule.calendarHint')}
            onChange={(calendar) => {
              change({ ...trigger, calendar });
            }}
          />
          <ChoicePart
            label={t('config.automations.schedule.edge')}
            pointer="/trigger/edge"
            parts={parts}
            value={trigger['edge']}
            options={['start', 'end', 'both'].map((value) => ({
              value,
              label: t(`config.automations.schedule.edges.${value}`),
            }))}
            onChange={(edge) => {
              change({ ...trigger, edge });
            }}
          />
        </>
      ) : null}
      {when === 'sun' ? <SunForm {...props} here={here} /> : null}
    </>
  );
}

/** A time of the day and its weekdays. */
function DailyForm(props: { parts: EditorParts; cron: string; onChange(cron: string): void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const daily = dailyOf(props.cron) ?? { time: '08:00', days: [] };
  // 7 January 2024 was a Sunday.
  const dayName = (day: number) =>
    new Intl.DateTimeFormat(culture, { weekday: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(2024, 0, 7 + day)));
  return (
    <>
      <PartField label={t('config.automations.schedule.time')} pointer="/trigger/cron" parts={props.parts}>
        {(aria) => (
          <input
            {...aria}
            type="time"
            className={`${fieldClass} self-start`}
            value={daily.time}
            onChange={(event) => {
              // Emptied while it is typed: the time stays until there is another one.
              if (event.target.value !== '') {
                props.onChange(cronOf({ ...daily, time: event.target.value.slice(0, 5) }));
              }
            }}
          />
        )}
      </PartField>
      <fieldset className="flex flex-wrap gap-3 text-sm">
        <legend className="font-medium">{t('config.automations.schedule.days')}</legend>
        {weekdays.map((day) => {
          const checked = daily.days.includes(day);
          return (
            <label key={day} className="flex items-center gap-1">
              <input
                type="checkbox"
                checked={checked}
                // Without a day it would never start.
                disabled={checked && daily.days.length === 1}
                onChange={() => {
                  const days = checked ? daily.days.filter((other) => other !== day) : [...daily.days, day];
                  props.onChange(cronOf({ ...daily, days }));
                }}
              />
              {dayName(day)}
            </label>
          );
        })}
      </fieldset>
    </>
  );
}

function SunForm(props: TriggerPartProps & { here: Coordinates | undefined }) {
  const t = useT('app');
  const { parts, trigger, change, set, here } = props;
  const offset = offsetOf(textOf(trigger['offset']));
  const [before, setBefore] = useState(offset.before);
  const isBefore = offset.duration === '' ? before : offset.before;
  const write = (sign: boolean, duration: string | null) => {
    set('offset', duration === null || duration === '' ? undefined : `${sign ? '-' : ''}${duration}`);
  };
  return (
    <>
      <ChoicePart
        label={t('config.automations.schedule.sun')}
        pointer="/trigger/event"
        parts={parts}
        value={trigger['event']}
        options={['sunrise', 'sunset'].map((value) => ({
          value,
          label: t(`config.automations.schedule.suns.${value}`),
        }))}
        onChange={(event) => {
          change({ ...trigger, event });
        }}
      />
      <div className="flex flex-wrap items-end gap-4">
        <DurationField
          label={t('config.automations.schedule.offset')}
          value={offset.duration === '' ? undefined : offset.duration}
          optional
          maxSeconds={12 * 3600}
          messages={parts.messagesUnder('/trigger/offset')}
          onChange={(value) => {
            write(isBefore, value);
          }}
        />
        <select
          aria-label={t('config.automations.schedule.side')}
          className={fieldClass}
          value={isBefore ? 'before' : 'after'}
          onChange={(event) => {
            const next = event.target.value === 'before';
            setBefore(next);
            write(next, offset.duration);
          }}
        >
          <option value="before">{t('config.automations.schedule.sides.before')}</option>
          <option value="after">{t('config.automations.schedule.sides.after')}</option>
        </select>
      </div>
      <div className="flex flex-wrap items-end gap-4">
        {(['latitude', 'longitude'] as const).map((name) => (
          <NumberPart
            key={name}
            label={t(`config.automations.schedule.${name}`)}
            pointer={`/trigger/${name}`}
            parts={parts}
            whole={false}
            min={name === 'latitude' ? -90 : -180}
            max={name === 'latitude' ? 90 : 180}
            value={trigger[name]}
            onChange={(value) => {
              set(name, value);
            }}
          />
        ))}
        <button
          type="button"
          className={buttonClass}
          disabled={here === undefined}
          onClick={() => {
            change({ ...trigger, latitude: here?.latitude, longitude: here?.longitude });
          }}
        >
          {t('config.automations.schedule.fromPlace')}
        </button>
      </div>
      <p className="text-xs text-wp-text-muted">
        {t(here === undefined ? 'config.automations.schedule.noPlace' : 'config.automations.schedule.placeHint')}
      </p>
    </>
  );
}

export function MaintenanceForm(props: TriggerPartProps) {
  const t = useT('app');
  const { parts, trigger, change } = props;
  return (
    <WordsPart
      label={t('config.automations.trigger.changes')}
      pointer="/trigger/changes"
      parts={parts}
      value={trigger['changes']}
      options={['started', 'ended'].map((value) => ({
        value,
        label: t(`config.automations.trigger.changeNames.${value}`),
      }))}
      onChange={(changes) => {
        change({ ...trigger, changes });
      }}
    />
  );
}

/**
 * The address another system calls and the secret it signs with (AUT §6). The secret belongs to the published automation, is
 * shown once, and another one takes its place at once: so it is made after a proof, and never by saving the document.
 */
export function WebhookSecret() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { api } = useOperation();
  const mayEdit = usePermission('config.automations.edit').allowed;
  const mayRun = usePermission('automations.run').allowed;
  const records = useAutomationRecords().data;
  const published = records?.find((record) => record.id === id);
  const trigger = published?.document['trigger'];
  const isPublished = isMembers(trigger) && trigger['kind'] === 'webhook';
  const [asking, setAsking] = useState(false);
  const [copied, setCopied] = useState(false);
  const make = useMutation({
    // Not kept when the page is left: it is shown this once.
    gcTime: 0,
    mutationFn: async (stepUpToken: string) =>
      (
        await api.send<{ path: string; secret: string }>(
          'POST',
          `/api/v1/automations/${encodeURIComponent(id)}/hook-secret`,
          { body: { stepUpToken } },
        )
      ).body,
  });
  const secret = make.data?.secret;
  return (
    <div className="flex flex-col gap-2 text-sm" data-testid="webhook-secret">
      <p>
        {t('config.automations.webhook.address')}{' '}
        <code dir="ltr" className="select-all">{`/api/v1/automations/hooks/${id}`}</code>
      </p>
      <p className="text-xs text-wp-text-muted">{t('config.automations.webhook.hint')}</p>
      {records === undefined ? null : !isPublished ? (
        <p className="text-xs text-wp-text-muted">{t('config.automations.webhook.publishFirst')}</p>
      ) : mayEdit && mayRun ? (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          disabled={make.isPending}
          onClick={() => {
            setCopied(false);
            setAsking(true);
          }}
        >
          {t('config.automations.webhook.make')}
        </button>
      ) : (
        <p className="text-xs text-wp-text-muted">{t('config.automations.webhook.notAllowed')}</p>
      )}
      {make.error === null ? null : <PageError error={make.error} />}
      {secret === undefined ? null : (
        <div role="status" className="flex flex-col gap-1 rounded border border-wp-border p-2">
          <p>{t('config.automations.webhook.once')}</p>
          <div className="flex flex-wrap items-center gap-2">
            <code dir="ltr" className="select-all break-all">
              {secret}
            </code>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                void navigator.clipboard.writeText(secret).then(() => {
                  setCopied(true);
                });
              }}
            >
              {t(copied ? 'config.workstations.copied' : 'config.workstations.copy')}
            </button>
          </div>
        </div>
      )}
      {asking ? (
        <StepUpDialog
          open
          description={t('config.automations.webhook.stepUp')}
          onCancel={() => {
            setAsking(false);
          }}
          onVerified={(token) => {
            setAsking(false);
            make.mutate(token);
          }}
        />
      ) : null}
    </div>
  );
}
