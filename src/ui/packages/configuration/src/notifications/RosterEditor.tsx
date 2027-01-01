import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, Checkbox, IconButton, TextInput } from '@watchpoint/ui';
import { Plus, Trash2 } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { useParams } from 'react-router';
import { EditorSection } from '../alarms/alarmFields.tsx';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { ProblemField } from '../registry/fields.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { fieldIdOf } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { ZoneSelect } from './ZoneSelect.tsx';
import { HeldInput, wholeNumber } from './HeldInput.tsx';
import { RecipientsField, type Recipient } from './recipients.tsx';
import {
  rosterObjectType,
  rostersPath,
  swapEntry,
  todayIn,
  weekdays,
  type RosterEntry,
  type RosterShift,
} from './rosters.ts';

const entriesOf = (parts: EditorParts) => (parts.value['entries'] as RosterEntry[] | undefined) ?? [];

function Shifts(props: {
  shifts: readonly RosterShift[];
  messagesAt(pointer: string): string[];
  onChange(shifts: RosterShift[]): void;
}) {
  const t = useT('app');
  const { shifts } = props;
  const set = (index: number, change: Partial<RosterShift>) => {
    props.onChange(shifts.map((shift, i) => (i === index ? { ...shift, ...change } : shift)));
  };
  return (
    <div className="flex flex-col gap-2 text-sm">
      {shifts.map((shift, index) => (
        <fieldset key={index} className="flex flex-wrap items-center gap-2" data-testid="shift">
          <legend className="mb-1 font-semibold">{t('config.notifications.rosters.shift')}</legend>
          {weekdays.map((day) => (
            <Checkbox
              key={day}

              checked={shift.days?.includes(day) ?? false}
              onChange={(event) => {
                set(index, {
                  days: weekdays.filter((d) => (d === day ? event.target.checked : shift.days?.includes(d))),
                });
              }}
            >
              {t(`config.notifications.rosters.days.${day}`)}
            </Checkbox>
          ))}
          {(['start', 'end'] as const).map((side) => (
            <ProblemField key={side} label={t(`config.notifications.rosters.${side}`)} className="max-w-xs">
              <HeldInput
                type="time"
                value={shift[side].slice(0, 5)}
                parse={(text) => (/^\d{2}:\d{2}$/.test(text) ? `${text}:00` : undefined)}
                onValue={(time) => {
                  set(index, { [side]: time });
                }}
              />
            </ProblemField>
          ))}
          {shift.end <= shift.start ? (
            <span className="text-sm text-wp-text-muted">{t('config.notifications.rosters.nextDay')}</span>
          ) : null}
          <IconButton
            variant="quiet"
            label={t('config.notifications.rosters.removeShift')}
            size="sm"
            onClick={() => {
              props.onChange(shifts.filter((_, i) => i !== index));
            }}
          >
            <Trash2 aria-hidden="true" />
          </IconButton>
          <FieldProblems messages={props.messagesAt(`/ranges/${String(index)}/days`)} />
        </fieldset>
      ))}
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
        onClick={() => {
          props.onChange([
            ...shifts,
            { days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'], start: '08:00:00', end: '18:00:00' },
          ]);
        }}
      >
        {t('config.notifications.rosters.addShift')}
      </Button>
    </div>
  );
}

/** Whether an entry stands in for the others on some dates (NOT §10, swap). */
const isSwap = (entry: RosterEntry) => entry.from != null || entry.to != null;

function Entry(props: { parts: EditorParts; index: number; entry: RosterEntry }) {
  const t = useT('app');
  const { parts, index, entry } = props;
  const at = `/entries/${String(index)}`;
  const entries = entriesOf(parts);
  const store = (next: RosterEntry[]) => {
    parts.setValue({ ...parts.value, entries: next });
  };
  const set = (change: Partial<RosterEntry>) => {
    store(
      entries.map((e, i) =>
        i === index
          ? (Object.fromEntries(
              Object.entries({ ...e, ...change }).filter(([, value]) => value !== undefined && value !== null),
            ) as unknown as RosterEntry)
          : e,
      ),
    );
  };
  return (
    <EditorSection
      title={t(`config.notifications.rosters.${isSwap(entry) ? 'swapTitle' : 'entryTitle'}`, { number: index + 1 })}
      testId={`entry-${String(index)}`}
    >
      <RecipientsField
        label={t('config.notifications.rosters.people')}
        testId={`entry-${String(index)}-people`}
        recipients={entry.recipients ?? []}
        kinds={['user', 'contact']}
        onChange={(recipients) => {
          set({ recipients: recipients as Recipient[] });
        }}
        none={t('config.notifications.rosters.nobody')}
        max={50}
      />
      <FieldProblems messages={[...new Set(parts.messagesUnder(`${at}/recipients`))]} />
      <Shifts
        shifts={entry.ranges ?? []}
        messagesAt={(pointer) => parts.messagesAt(at + pointer)}
        onChange={(ranges) => {
          set({ ranges: ranges.length === 0 ? undefined : ranges } as Partial<RosterEntry>);
        }}
      />
      {(entry.ranges ?? []).length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.notifications.rosters.noShift')}</p>
      ) : null}
      <div className="flex flex-wrap gap-3">
        {(['from', 'to'] as const).map((side) => (
          <ProblemField
            key={side}
            label={t(`config.notifications.rosters.${side === 'from' ? 'firstDay' : 'lastDay'}`)}
            messages={parts.messagesAt(`${at}/${side}`)}
          >
            <TextInput
              type="date"
              size="sm"
              value={entry[side] ?? ''}
              onChange={(event) => {
                set({ [side]: event.target.value === '' ? null : event.target.value });
              }}
            />
          </ProblemField>
        ))}
        <ProblemField label={t('config.notifications.rosters.calendar')} messages={parts.messagesAt(`${at}/calendar`)}>
          <TextInput
            size="sm"
            value={entry.calendar ?? ''}
            onChange={(event) => {
              set({ calendar: event.target.value === '' ? null : event.target.value });
            }}
          />
        </ProblemField>
        <ProblemField label={t('config.notifications.rosters.order')}>
          <HeldInput
            type="number"
            step={1}
            className="w-24!"
            value={String(entry.order)}
            parse={wholeNumber()}
            onValue={(order) => {
              set({ order });
            }}
          />
        </ProblemField>
      </div>
      <p className="text-sm text-wp-text-muted">
        {t(`config.notifications.rosters.${isSwap(entry) ? 'swapHint' : 'orderHint'}`)}
      </p>
      <Button
        size="sm"
        className="self-start"
        onClick={() => {
          store(entries.filter((_, i) => i !== index));
        }}
      >
        {t('config.notifications.rosters.removeEntry')}
      </Button>
    </EditorSection>
  );
}

function RosterForm(props: { parts: EditorParts; isNew: boolean; swapOn: string | undefined }) {
  const t = useT('app');
  const { parts, swapOn } = props;
  const timeZone = useUserTimeZone();
  const entries = entriesOf(parts);
  const fallback = (parts.value['fallback'] as Recipient[] | undefined) ?? [];
  const zone = (parts.value['timeZone'] as string | undefined) ?? '';
  const set = (key: string, value: unknown) => {
    parts.setValue({
      ...Object.fromEntries(Object.entries(parts.value).filter(([name]) => name !== key)),
      ...(value === undefined ? {} : { [key]: value }),
    });
  };
  const addSwap = (day: string) => {
    set('entries', [...entries, swapEntry(entries, day)]);
  };

  // From a day of the plan: the swap of that day is there to be filled, once the roster is in the form.
  const swapped = useRef<string | undefined>(undefined);
  const ready = props.isNew || parts.value['name'] !== undefined;
  useEffect(() => {
    if (ready && !parts.readOnly && swapOn !== undefined && swapped.current !== swapOn) {
      swapped.current = swapOn;
      // One that is there already is the one to change.
      if (!entries.some((entry) => entry.from === swapOn && entry.to === swapOn)) {
        addSwap(swapOn);
      }
    }
    // Once for a day.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ready, parts.readOnly, swapOn]);

  return (
    <div className="flex flex-col gap-4">
      <EditorSection title={t('config.notifications.rosters.general')}>
        <ProblemField
          label={t('config.notifications.rosters.name')}
          id={fieldIdOf('/name') ?? ''}
          messages={parts.messagesAt('/name')}
        >
          <TextInput
            size="sm"
            value={(parts.value['name'] as string | undefined) ?? ''}
            onChange={(event) => {
              set('name', event.target.value === '' ? undefined : event.target.value);
            }}
          />
        </ProblemField>
        <ProblemField
          label={t('config.notifications.rosters.timeZone')}
          id={fieldIdOf('/timeZone') ?? ''}
          messages={parts.messagesAt('/timeZone')}
        >
          <ZoneSelect
            value={zone}
            onChange={(next) => {
              set('timeZone', next);
            }}
          />
        </ProblemField>
        <RecipientsField
          label={t('config.notifications.rosters.fallback')}
          testId="roster-fallback"
          recipients={fallback}
          kinds={['user', 'group', 'contact', 'address']}
          onChange={(next) => {
            set('fallback', next);
          }}
          none={t('config.notifications.rosters.noFallback')}
          max={50}
        />
        <p className="text-sm text-wp-text-muted">{t('config.notifications.rosters.fallbackHint')}</p>
        <FieldProblems messages={[...new Set(parts.messagesUnder('/fallback'))]} />
      </EditorSection>
      {entries.map((entry, index) => (
        <Entry key={index} parts={parts} index={index} entry={entry} />
      ))}
      <FieldProblems messages={parts.messagesAt('/entries')} />
      <div className="flex gap-2">
        <Button
          size="sm"
          onClick={() => {
            const order = Math.max(0, ...entries.map((entry) => entry.order)) + 10;
            set('entries', [...entries, { order, recipients: [] }]);
          }}
        >
          {t('config.notifications.rosters.addEntry')}
        </Button>
        <Button
          size="sm"
          onClick={() => {
            addSwap(todayIn(zone === '' ? timeZone : zone));
          }}
        >
          {t('config.notifications.rosters.addSwap')}
        </Button>
      </div>
    </div>
  );
}

/** `/config/notifications/rosters/:id` (UIF §9.1): who is on duty when, and the fallback. `?new=1` creates, `?swap=<day>` adds a swap. */
export function RosterEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const query = new URLSearchParams(currentPath.split('?')[1] ?? '');
  const isNew = query.get('new') === '1';
  const canEdit = usePermission(configPermissions.notificationsEdit).allowed;
  return (
    <ObjectEditor
      key={id}
      objectType={rosterObjectType}
      id={id}
      title={t('config.notifications.roster')}
      isNew={isNew}
      readOnly={!canEdit}
      actions={
        isNew ? null : (
          <TabLink to={`${rostersPath}/${id}/plan`} className={buttonClass}>
            {t('config.notifications.rosters.plan')}
          </TabLink>
        )
      }
    >
      {(parts) => <RosterForm parts={parts} isNew={isNew} swapOn={query.get('swap') ?? undefined} />}
    </ObjectEditor>
  );
}
