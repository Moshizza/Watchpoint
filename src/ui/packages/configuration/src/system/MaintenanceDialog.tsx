import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { ConfirmDialog, DateTimeInput } from '@watchpoint/ui';
import { Wrench } from 'lucide-react';
import { useId, useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useLocationPaths, useLocationRecords } from '../registry/queries.ts';
import { useGroupRecords } from '../users/queries.ts';
import {
  maintenanceEndBounds,
  maintenanceNotifications,
  useSystemApi,
  type MaintenanceImpact,
  type MaintenanceNotifications,
  type MaintenancePeriod,
  type MaintenanceScope,
} from './systemApi.ts';

export const maintenanceKey = ['system', 'maintenance'] as const;
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';
const hour = 3_600_000;

/** Shortest reason the server accepts (MNT `maintenance.reason_required`). */
export const minReasonLength = 5;

/** 23:59 of `now`'s day in `timeZone` (the "end of day" quick choice). */
export function endOfDay(now: Date, timeZone: string): Date {
  const parts = Object.fromEntries(
    new Intl.DateTimeFormat('en-US', {
      timeZone,
      year: 'numeric',
      month: 'numeric',
      day: 'numeric',
      hour: 'numeric',
      minute: 'numeric',
      hourCycle: 'h23',
    })
      .formatToParts(now)
      .map((part) => [part.type, Number(part.value)]),
  ) as Record<string, number>;
  const local = Date.UTC(parts['year'] ?? 1970, (parts['month'] ?? 1) - 1, parts['day'] ?? 1, parts['hour'] ?? 0);
  const offset = local + (parts['minute'] ?? 0) * 60_000 - Math.floor(now.getTime() / 60_000) * 60_000;
  return new Date(Date.UTC(parts['year'] ?? 1970, (parts['month'] ?? 1) - 1, parts['day'] ?? 1, 23, 59) - offset);
}

/** Problems of an expected end, as translation keys (empty when valid). */
export function expectedEndProblem(end: Date, now: Date): string | undefined {
  const delta = end.getTime() - now.getTime();
  if (delta <= maintenanceEndBounds.minMs) {
    return 'config.maintenance.endTooSoon';
  }
  return delta > maintenanceEndBounds.maxMs ? 'config.maintenance.endTooLate' : undefined;
}

/** Quick choices of an expected end: +1 h, +4 h, end of day. */
function QuickEnds(props: { from: Date; onPick(end: Date): void }) {
  const t = useT('app');
  const timeZone = useUserTimeZone();
  const choices: [string, () => Date][] = [
    ['plus1h', () => new Date(props.from.getTime() + hour)],
    ['plus4h', () => new Date(props.from.getTime() + 4 * hour)],
    ['endOfDay', () => endOfDay(new Date(), timeZone)],
  ];
  return (
    <div className="flex gap-2" data-testid="quick-ends">
      {choices.map(([key, end]) => (
        <button
          key={key}
          type="button"
          className={buttonClass}
          onClick={() => {
            props.onPick(end());
          }}
        >
          {t(`config.maintenance.quick.${key}`)}
        </button>
      ))}
    </div>
  );
}

interface MaintenanceForm {
  wholeSite: boolean;
  locations: string[];
  reason: string;
  expectedEnd: Date;
  autoEnd: boolean;
  notifications: MaintenanceNotifications;
  pauseNonSafetyAutomations: boolean;
  notifyGroup: string;
}

function formProblems(form: MaintenanceForm, now: Date): Record<string, string> {
  const problems: Record<string, string> = {};
  if (!form.wholeSite && form.locations.length === 0) {
    problems['scope'] = 'config.maintenance.scopeRequired';
  }
  if (form.reason.trim().length < minReasonLength) {
    problems['reason'] = 'config.maintenance.reasonShort';
  }
  const end = expectedEndProblem(form.expectedEnd, now);
  if (end !== undefined) {
    problems['expectedEnd'] = end;
  }
  return problems;
}

const scopeOf = (form: MaintenanceForm): MaintenanceScope =>
  form.wholeSite ? { wholeSite: true } : { wholeSite: false, locations: form.locations };

/** The impact step: who is locked out and what still runs, then the confirmation checkbox (MNT §5.2). */
function ImpactStep(props: { impact: MaintenanceImpact; confirmed: boolean; onConfirm(value: boolean): void }) {
  const t = useT('app');
  const { impact } = props;
  const stillRunning = (key: string) => {
    const text = t(key);
    return text.startsWith('⟦') ? key : text;
  };
  return (
    <div className="flex flex-col gap-2 text-sm" data-testid="maintenance-impact">
      <ul className="flex flex-col gap-1">
        <li data-testid="impact-sessions">
          {t('config.maintenance.impact.sessions', { count: impact.operationSessionsToClose })}
        </li>
        <li data-testid="impact-devices">
          {t('config.maintenance.impact.devices', { count: impact.devicesAffected })}
        </li>
        <li data-testid="impact-alarms">
          {t('config.maintenance.impact.alarms', { count: impact.openAlarmsAffected })}
        </li>
      </ul>
      <div className="grid grid-cols-2 gap-3">
        <section>
          <h3 className="font-semibold">{t('config.maintenance.impact.lockedOut')}</h3>
          <ul data-testid="impact-locked-out">
            {impact.usersLockedOut.map((user) => (
              <li key={user.userId}>
                <bdi>{user.displayName}</bdi>
              </li>
            ))}
          </ul>
        </section>
        <section>
          <h3 className="font-semibold">{t('config.maintenance.impact.keepingAccess')}</h3>
          <ul data-testid="impact-keeping-access">
            {impact.usersKeepingAccess.map((user) => (
              <li key={user.userId}>
                <bdi>{user.displayName}</bdi>
              </li>
            ))}
          </ul>
        </section>
      </div>
      <section>
        <h3 className="font-semibold">{t('config.maintenance.impact.stillRunning')}</h3>
        <ul data-testid="impact-still-running">
          {impact.stillRunning.map((key) => (
            <li key={key}>{stillRunning(key)}</li>
          ))}
        </ul>
      </section>
      <label className="flex items-center gap-2 font-medium">
        <input
          type="checkbox"
          checked={props.confirmed}
          onChange={(event) => {
            props.onConfirm(event.target.checked);
          }}
        />
        {t('config.maintenance.impact.confirm', { count: impact.usersLockedOut.length })}
      </label>
    </div>
  );
}

/**
 * Starts maintenance (UIF §11, `config.maintenance`): scope, reason, expected end with quick choices, auto-end,
 * notification mode, automations, notify group; then the impact step and its confirmation checkbox; then start.
 */
export function MaintenanceDialog(props: { onClose(): void }) {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const timeZone = useUserTimeZone();
  const locations = useLocationRecords().data ?? [];
  const paths = useLocationPaths();
  const groups = useGroupRecords().data ?? [];
  const ids = { reason: useId(), locations: useId(), notifications: useId(), group: useId(), end: useId() };
  const [form, setForm] = useState<MaintenanceForm>(() => ({
    wholeSite: true,
    locations: [],
    reason: '',
    expectedEnd: new Date(Date.now() + hour),
    autoEnd: true,
    notifications: 'continue',
    pauseNonSafetyAutomations: false,
    notifyGroup: '',
  }));
  const [attempted, setAttempted] = useState(false);
  const [confirmed, setConfirmed] = useState(false);
  const impact = useMutation({ mutationFn: (scope: MaintenanceScope) => system.maintenanceImpact(scope) });
  const start = useMutation({
    mutationFn: (token: string) =>
      system.startMaintenance({
        scope: scopeOf(form),
        reason: form.reason.trim(),
        expectedEnd: form.expectedEnd.toISOString(),
        autoEnd: form.autoEnd,
        notifications: form.notifications,
        pauseNonSafetyAutomations: form.pauseNonSafetyAutomations,
        ...(form.notifyGroup === '' ? {} : { notifyGroup: form.notifyGroup }),
        impactConfirmationToken: token,
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: maintenanceKey });
      props.onClose();
    },
  });
  const set = (patch: Partial<MaintenanceForm>) => {
    setForm((current) => ({ ...current, ...patch }));
  };
  const problems = formProblems(form, new Date());
  const shown = attempted ? problems : {};
  const next = () => {
    setAttempted(true);
    if (Object.keys(problems).length === 0) {
      setConfirmed(false);
      impact.mutate(scopeOf(form));
    }
  };
  const impactData = impact.data;
  const problem = (key: string) =>
    shown[key] === undefined ? null : (
      <span role="alert" className="text-wp-state-alarm-fg" data-testid={`problem-${key}`}>
        {t(shown[key])}
      </span>
    );
  return (
    <Dialog
      title={t('config.maintenance.title')}
      onClose={props.onClose}
      testId="maintenance-dialog"
      wide={impactData !== undefined}
      footer={
        impactData === undefined ? (
          <>
            <button type="button" className={buttonClass} onClick={props.onClose}>
              {t('dialog.cancel')}
            </button>
            <button type="button" className={primaryButtonClass} disabled={impact.isPending} onClick={next}>
              {t('config.maintenance.next')}
            </button>
          </>
        ) : (
          <>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                impact.reset();
              }}
            >
              {t('config.maintenance.back')}
            </button>
            <button
              type="button"
              className={primaryButtonClass}
              disabled={!confirmed || start.isPending}
              onClick={() => {
                start.mutate(impactData.confirmationToken);
              }}
            >
              {t('config.maintenance.start')}
            </button>
          </>
        )
      }
    >
      {impactData === undefined ? (
        <div className="flex flex-col gap-3 text-sm" data-testid="maintenance-form">
          <fieldset className="flex flex-col gap-1">
            <legend className="font-medium">{t('config.maintenance.scope')}</legend>
            <label className="flex items-center gap-2">
              <input
                type="radio"
                name="maintenance-scope"
                checked={form.wholeSite}
                onChange={() => {
                  set({ wholeSite: true });
                }}
              />
              {t('config.maintenance.wholeSite')}
            </label>
            <label className="flex items-center gap-2">
              <input
                type="radio"
                name="maintenance-scope"
                checked={!form.wholeSite}
                onChange={() => {
                  set({ wholeSite: false });
                }}
              />
              {t('config.maintenance.someLocations')}
            </label>
            {form.wholeSite ? null : (
              <>
                <label htmlFor={ids.locations}>{t('config.maintenance.locations')}</label>
                <select
                  id={ids.locations}
                  multiple
                  className={fieldClass}
                  value={form.locations}
                  onChange={(event) => {
                    set({ locations: Array.from(event.target.selectedOptions, (option) => option.value) });
                  }}
                >
                  {locations.map((location) => (
                    <option key={location.id} value={location.id}>
                      {paths.get(location.id) ?? location.id}
                    </option>
                  ))}
                </select>
              </>
            )}
            {problem('scope')}
          </fieldset>
          <div className="flex flex-col gap-1">
            <label htmlFor={ids.reason}>{t('config.maintenance.reason')}</label>
            <textarea
              id={ids.reason}
              className={fieldClass}
              value={form.reason}
              aria-invalid={shown['reason'] !== undefined}
              onChange={(event) => {
                set({ reason: event.target.value });
              }}
            />
            {problem('reason')}
          </div>
          <fieldset className="flex flex-col gap-1" aria-describedby={ids.end}>
            <legend className="font-medium">{t('config.maintenance.expectedEnd')}</legend>
            <DateTimeInput
              value={form.expectedEnd}
              timeZone={timeZone}
              onChange={(end) => {
                set({ expectedEnd: end });
              }}
            />
            <QuickEnds
              from={new Date()}
              onPick={(end) => {
                set({ expectedEnd: end });
              }}
            />
            <span id={ids.end} className="text-wp-text-muted">
              {t('config.maintenance.endBounds')}
            </span>
            {problem('expectedEnd')}
          </fieldset>
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              checked={form.autoEnd}
              onChange={(event) => {
                set({ autoEnd: event.target.checked });
              }}
            />
            {t('config.maintenance.autoEnd')}
          </label>
          <div className="flex flex-col gap-1">
            <label htmlFor={ids.notifications}>{t('config.maintenance.notifications')}</label>
            <select
              id={ids.notifications}
              className={fieldClass}
              value={form.notifications}
              onChange={(event) => {
                set({ notifications: event.target.value as MaintenanceNotifications });
              }}
            >
              {maintenanceNotifications.map((mode) => (
                <option key={mode} value={mode}>
                  {t(`config.maintenance.notification.${mode}`)}
                </option>
              ))}
            </select>
          </div>
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              checked={form.pauseNonSafetyAutomations}
              onChange={(event) => {
                set({ pauseNonSafetyAutomations: event.target.checked });
              }}
            />
            {t('config.maintenance.pauseAutomations')}
          </label>
          <div className="flex flex-col gap-1">
            <label htmlFor={ids.group}>{t('config.maintenance.notifyGroup')}</label>
            <select
              id={ids.group}
              className={fieldClass}
              value={form.notifyGroup}
              onChange={(event) => {
                set({ notifyGroup: event.target.value });
              }}
            >
              <option value="">{t('config.maintenance.noGroup')}</option>
              {groups.map((group) => (
                <option key={group.id} value={group.id}>
                  {group.name}
                </option>
              ))}
            </select>
          </div>
          {impact.error === null ? null : <PageError error={impact.error} />}
        </div>
      ) : (
        <>
          <ImpactStep impact={impactData} confirmed={confirmed} onConfirm={setConfirmed} />
          {start.error === null ? null : <PageError error={start.error} />}
        </>
      )}
    </Dialog>
  );
}

/** Top bar button opening the maintenance dialog (UIF §4: maintenance is a dialog, not a section). */
export function MaintenanceButton() {
  const t = useT('app');
  const allowed = usePermission(configPermissions.maintenance).allowed;
  const [open, setOpen] = useState(false);
  if (!allowed) {
    return null;
  }
  return (
    <>
      <button
        type="button"
        className="flex items-center gap-1 rounded border border-wp-border px-2 py-0.5 text-sm"
        data-testid="maintenance-button"
        onClick={() => {
          setOpen(true);
        }}
      >
        <Wrench className="h-4 w-4" aria-hidden="true" />
        {t('config.maintenance.open')}
      </button>
      {open ? (
        <MaintenanceDialog
          onClose={() => {
            setOpen(false);
          }}
        />
      ) : null}
    </>
  );
}

/** Extends an active period: a new expected end (quick choices from the current one). */
function ExtendDialog(props: { period: MaintenancePeriod; onClose(): void }) {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const timeZone = useUserTimeZone();
  const current = new Date(props.period.expectedEnd);
  const [end, setEnd] = useState(() => new Date(current.getTime() + hour));
  const extend = useMutation({
    mutationFn: () => system.extendMaintenance(props.period, end.toISOString()),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: maintenanceKey });
      props.onClose();
    },
  });
  const problem = expectedEndProblem(end, new Date());
  return (
    <Dialog
      title={t('config.maintenance.extendTitle')}
      onClose={props.onClose}
      testId="maintenance-extend"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.cancel')}
          </button>
          <button
            type="button"
            className={primaryButtonClass}
            disabled={problem !== undefined || extend.isPending}
            onClick={() => {
              extend.mutate();
            }}
          >
            {t('config.maintenance.extend')}
          </button>
        </>
      }
    >
      <fieldset className="flex flex-col gap-1 text-sm">
        <legend className="font-medium">{t('config.maintenance.expectedEnd')}</legend>
        <DateTimeInput value={end} timeZone={timeZone} onChange={setEnd} />
        <QuickEnds from={current} onPick={setEnd} />
        {problem === undefined ? null : (
          <span role="alert" className="text-wp-state-alarm-fg">
            {t(problem)}
          </span>
        )}
      </fieldset>
      {extend.error === null ? null : <PageError error={extend.error} />}
    </Dialog>
  );
}

/** Active maintenance periods with end and extend buttons (UIF §4 `ConfigBanner`, MNT §5.5), for configurators. */
export function MaintenanceBanner() {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const paths = useLocationPaths();
  const allowed = usePermission(configPermissions.maintenance).allowed;
  const active = useQuery({
    queryKey: maintenanceKey,
    queryFn: () => system.activeMaintenance(),
    enabled: allowed,
    refetchInterval: 60_000,
  });
  const [extending, setExtending] = useState<MaintenancePeriod | undefined>(undefined);
  const [ending, setEnding] = useState<MaintenancePeriod | undefined>(undefined);
  const end = useMutation({
    mutationFn: (id: string) => system.endMaintenance(id),
    onSuccess: () => {
      setEnding(undefined);
      void queryClient.invalidateQueries({ queryKey: maintenanceKey });
    },
  });
  const periods = active.data ?? [];
  if (!allowed || periods.length === 0) {
    return null;
  }
  return (
    <div
      role="status"
      data-testid="maintenance-banner"
      className="flex flex-col gap-1 border-t border-wp-border bg-wp-state-warning-bg p-2 text-sm text-wp-state-warning-fg"
    >
      {periods.map((period) => (
        <div key={period.id} className="flex flex-wrap items-center gap-2" data-testid={`maintenance-${period.id}`}>
          <Wrench className="h-4 w-4" aria-hidden="true" />
          <span className="flex-1">
            {t('config.maintenance.banner', {
              scope: period.wholeSite
                ? t('config.maintenance.wholeSite')
                : (period.locations ?? []).map((id) => paths.get(id) ?? id).join(', '),
              end: formatDateTime(period.expectedEnd, { culture, timeZone, style: 'short' }),
              reason: period.reason,
            })}
          </span>
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setExtending(period);
            }}
          >
            {t('config.maintenance.extend')}
          </button>
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setEnding(period);
            }}
          >
            {t('config.maintenance.end')}
          </button>
        </div>
      ))}
      {end.error === null ? null : <PageError error={end.error} />}
      {extending === undefined ? null : (
        <ExtendDialog
          period={extending}
          onClose={() => {
            setExtending(undefined);
          }}
        />
      )}
      <ConfirmDialog
        open={ending !== undefined}
        title={t('config.maintenance.endTitle')}
        description={t('config.maintenance.endConfirm')}
        confirmLabel={t('config.maintenance.end')}
        isDestructive
        confirmDisabled={end.isPending}
        onConfirm={() => {
          if (ending !== undefined) {
            end.mutate(ending.id);
          }
        }}
        onOpenChange={(open) => {
          if (!open) {
            setEnding(undefined);
          }
        }}
      />
    </div>
  );
}
