import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useErrorText, useTabs } from '@watchpoint/operation';
import { Check, Minus, Pencil, Plus } from 'lucide-react';
import { useEffect, useId, useMemo, useState } from 'react';
import { useSearchParams } from 'react-router';
import { draftRoute } from '../drafts/DraftBar.tsx';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { useLocationPaths, useNameText, useServerRecords, useTagRecords } from '../registry/queries.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { CompareUsers } from './CompareUsers.tsx';
import { useAllUsers, useGroupRecords, usePermissionText, useUserNames, usersKeys } from './queries.ts';
import { useScopeText } from './RightsEditor.tsx';
import {
  copyModes,
  copyWhat,
  previewLifetimeMs,
  scopeReferences,
  useRightsCopyApi,
  type CopyMode,
  type CopyOperation,
  type CopyPreview,
  type CopyRequest,
  type CopyWhat,
  type GrantDiff,
  type ScopeEntityKind,
  type TargetPreview,
} from './rightsCopyApi.ts';
import { templatesFirst } from './queries.ts';
import { isProtectedAccount, useIsAdministrator, useUsersApi } from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';
const historyKey = ['users', 'rightsCopy', 'history'] as const;

/** Steps of the wizard (UIF §10). */
export const wizardSteps = ['source', 'targets', 'what', 'scope', 'preview', 'apply'] as const;
export type WizardStep = (typeof wizardSteps)[number];

/** Text of a code of the `errors` namespace (warnings, skip reasons), the code itself when unknown. */
function useCodeText(): (code: string, args?: Record<string, unknown>) => string {
  const errorText = useErrorText();
  return (code, args = {}) => errorText(new ApiError({ status: 0, code, args })).title;
}

/** `mm:ss` left of a preview, from its creation time. */
export function remaining(createdAt: number, now: number): number {
  return Math.max(0, createdAt + previewLifetimeMs - now);
}

function useNow(active: boolean): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!active) {
      return undefined;
    }
    const timer = setInterval(() => {
      setNow(Date.now());
    }, 1000);
    return () => {
      clearInterval(timer);
    };
  }, [active]);
  return now;
}

const diffStyle: Record<string, { className: string; Icon: typeof Plus }> = {
  Added: { className: 'text-wp-state-normal-fg', Icon: Plus },
  Removed: { className: 'text-wp-state-alarm-fg', Icon: Minus },
  Changed: { className: 'text-wp-state-warning-fg', Icon: Pencil },
};

/** One grant change: colour, icon and text (UIF-U-108: never colour alone). */
function DiffLine(props: { diff: GrantDiff }) {
  const t = useT('app');
  const text = usePermissionText();
  const scopeText = useScopeText();
  const style = diffStyle[props.diff.kind] ?? { className: '', Icon: Check };
  const grant = props.diff.after ?? props.diff.before;
  const { Icon } = style;
  return (
    <li className={`flex items-center gap-2 ${style.className}`} data-diff={props.diff.kind}>
      <Icon aria-hidden="true" className="h-3 w-3" />
      <span className="font-medium">{t(`config.users.copy.diff.${props.diff.kind}`)}</span>
      <span>{grant === null ? '' : text.label(grant.permission)}</span>
      <span className="text-wp-text-muted">{grant === null ? '' : scopeText(grant.scope)}</span>
    </li>
  );
}

/** A target's changes, expandable; skipped grants with their reasons. */
function TargetDiff(props: { target: TargetPreview }) {
  const t = useT('app');
  const codeText = useCodeText();
  const text = usePermissionText();
  const { target } = props;
  return (
    <details className="rounded border border-wp-border" data-testid={`target-${target.user}`}>
      <summary className="cursor-pointer px-2 py-1">
        <bdi>{target.displayName}</bdi>{' '}
        <span className="text-xs text-wp-text-muted">
          {t('config.users.copy.targetSummary', {
            added: target.grants.filter((g) => g.kind === 'Added').length,
            removed: target.grants.filter((g) => g.kind === 'Removed').length,
            changed: target.grants.filter((g) => g.kind === 'Changed').length,
          })}
        </span>
      </summary>
      <ul className="flex flex-col gap-1 px-2 py-1 text-sm">
        {target.grants.map((diff, index) => (
          <DiffLine key={`${diff.kind}-${String(index)}`} diff={diff} />
        ))}
        {target.fields.map((field) => (
          <li key={field.field} data-diff="field">
            {t('config.users.copy.fieldChange', {
              field: t(`config.users.copy.fields.${field.field}`),
              before: field.before ?? '—',
              after: field.after ?? '—',
            })}
          </li>
        ))}
      </ul>
      {target.skippedGrants.length === 0 ? null : (
        <ul className="flex flex-col gap-1 px-2 py-1 text-sm" data-testid="skipped-grants">
          {target.skippedGrants.map((skipped, index) => (
            <li key={`${skipped.grant.permission}-${String(index)}`}>
              {t('config.users.copy.skippedGrant', {
                permission: text.label(skipped.grant.permission),
                reason: codeText(skipped.reasonCode),
              })}
            </li>
          ))}
        </ul>
      )}
    </details>
  );
}

/** Step 5: totals, warnings, per-target diffs, skipped grants and targets, the preview's countdown. */
export function PreviewStep(props: {
  preview: CopyPreview;
  createdAt: number;
  onRefresh(): void;
  refreshing: boolean;
}) {
  const t = useT('app');
  const codeText = useCodeText();
  const now = useNow(true);
  const left = remaining(props.createdAt, now);
  const included = props.preview.targets.filter((target) => target.status !== 'Skipped');
  const skipped = props.preview.targets.filter((target) => target.status === 'Skipped');
  const minutes = Math.floor(left / 60_000);
  const seconds = Math.floor((left % 60_000) / 1000);
  return (
    <div className="flex flex-col gap-3" data-testid="copy-preview">
      <p data-testid="preview-totals">
        {t('config.users.copy.totals', {
          added: props.preview.totalAdded,
          removed: props.preview.totalRemoved,
          changed: props.preview.totalChanged,
          users: included.length,
        })}
      </p>
      <p data-testid="preview-countdown" className="text-sm">
        {left === 0
          ? t('config.users.copy.expired')
          : t('config.users.copy.validFor', { time: `${String(minutes)}:${String(seconds).padStart(2, '0')}` })}
        <button type="button" className={`${buttonClass} ms-2`} disabled={props.refreshing} onClick={props.onRefresh}>
          {t('config.users.copy.previewAgain')}
        </button>
      </p>
      {props.preview.warnings.length === 0 ? null : (
        <ul aria-label={t('config.users.copy.warnings')} className="flex flex-col gap-1" data-testid="warnings">
          {props.preview.warnings.map((warning, index) => (
            <li key={`${warning.code}-${String(index)}`} className="text-sm text-wp-state-warning-fg">
              {codeText(warning.code, warning.args)}
            </li>
          ))}
        </ul>
      )}
      <div className="flex flex-col gap-2">
        {included.map((target) => (
          <TargetDiff key={target.user} target={target} />
        ))}
      </div>
      {skipped.length === 0 ? null : (
        <section aria-label={t('config.users.copy.skippedTargets')} data-testid="skipped-targets">
          <h3 className="text-sm font-medium">{t('config.users.copy.skippedTargets')}</h3>
          <ul className="text-sm">
            {skipped.map((target) => (
              <li key={target.user}>
                <bdi>{target.displayName}</bdi>: {codeText(target.skipReason ?? '')}
              </li>
            ))}
          </ul>
        </section>
      )}
    </div>
  );
}

/** Step 4: each location, server, device and tag the source's grants refer to: keep it, or map it to another. */
function ScopeStep(props: {
  references: { kind: ScopeEntityKind; id: string }[];
  mapping: Record<string, string>;
  onChange(mapping: Record<string, string>): void;
}) {
  const t = useT('app');
  const paths = useLocationPaths();
  const servers = useServerRecords().data ?? [];
  const tags = useTagRecords().data ?? [];
  const name = useNameText();
  const optionsOf = (kind: ScopeEntityKind): { value: string; label: string }[] => {
    switch (kind) {
      case 'location':
        return [...paths].map(([value, label]) => ({ value, label })).sort((a, b) => a.label.localeCompare(b.label));
      case 'server':
        return servers.map((server) => ({
          value: server.id,
          label: typeof server.displayName === 'string' ? server.displayName : name(server.displayName),
        }));
      case 'tag':
        return tags.map((tag) => ({ value: tag.id, label: name(tag.name) }));
      default:
        return [];
    }
  };
  const labelOf = (kind: ScopeEntityKind, id: string) =>
    optionsOf(kind).find((option) => option.value === id)?.label ?? id;
  const kept = props.references.filter((ref) => (props.mapping[`${ref.kind}:${ref.id}`] ?? '') === '');
  if (props.references.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.users.copy.noReferences')}</p>;
  }
  return (
    <div className="flex flex-col gap-3">
      <table className="w-full text-sm" data-testid="scope-translation">
        <thead>
          <tr>
            <th scope="col">{t('config.users.copy.referenceKind')}</th>
            <th scope="col">{t('config.users.copy.reference')}</th>
            <th scope="col">{t('config.users.copy.mapTo')}</th>
          </tr>
        </thead>
        <tbody>
          {props.references.map((ref) => {
            const key = `${ref.kind}:${ref.id}`;
            const options = optionsOf(ref.kind).filter((option) => option.value !== ref.id);
            return (
              <tr key={key} data-testid={`reference-${ref.id}`}>
                <td>{t(`config.users.copy.kinds.${ref.kind}`)}</td>
                <td>
                  <bdi>{labelOf(ref.kind, ref.id)}</bdi>
                </td>
                <td>
                  {options.length === 0 ? (
                    t('config.users.copy.keep')
                  ) : (
                    <select
                      className={fieldClass}
                      aria-label={t('config.users.copy.mapNamed', { name: labelOf(ref.kind, ref.id) })}
                      value={props.mapping[key] ?? ''}
                      onChange={(event) => {
                        props.onChange({ ...props.mapping, [key]: event.target.value });
                      }}
                    >
                      <option value="">{t('config.users.copy.keep')}</option>
                      {options.map((option) => (
                        <option key={option.value} value={option.value}>
                          {option.label}
                        </option>
                      ))}
                    </select>
                  )}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
      <div data-testid="unmapped">
        {kept.length === 0 ? (
          <p className="text-sm">{t('config.users.copy.allMapped')}</p>
        ) : (
          <>
            <p className="text-sm">{t('config.users.copy.unmapped', { count: kept.length })}</p>
            <ul className="text-sm">
              {kept.map((ref) => (
                <li key={`${ref.kind}:${ref.id}`}>
                  <bdi>{labelOf(ref.kind, ref.id)}</bdi>
                </li>
              ))}
            </ul>
          </>
        )}
      </div>
    </div>
  );
}

interface WizardState {
  source: string;
  targetUsers: string[];
  targetGroups: string[];
  skipAdministrators: boolean;
  skipDisabled: boolean;
  what: CopyWhat[];
  mode: CopyMode | '';
  mapping: Record<string, string>;
}

const initialState: WizardState = {
  source: '',
  targetUsers: [],
  targetGroups: [],
  skipAdministrators: true,
  skipDisabled: true,
  what: ['grants'],
  mode: '',
  mapping: {},
};

/** The request of a wizard state: mapped references only ("keep" sends nothing). */
export function copyRequestOf(state: WizardState): CopyRequest {
  return {
    source: state.source,
    targetUsers: state.targetUsers,
    targetGroups: state.targetGroups,
    what: state.what,
    mode: state.mode === '' ? 'merge' : state.mode,
    scopeTranslation: Object.entries(state.mapping)
      .filter(([, to]) => to !== '')
      .map(([key, to]) => {
        const [kind, from] = key.split(':') as [ScopeEntityKind, string];
        return { kind, from, to };
      }),
    skipAdministrators: state.skipAdministrators,
    skipDisabled: state.skipDisabled,
  };
}

/** Whether a step's input is complete, so the wizard may go on (UIF-U-104). */
export function stepValid(step: WizardStep, state: WizardState): boolean {
  switch (step) {
    case 'source':
      return state.source !== '';
    case 'targets':
      return state.targetUsers.length + state.targetGroups.length > 0;
    case 'what':
      return state.what.length > 0 && state.mode !== '';
    default:
      return true;
  }
}

/** Rights copy (UIF §10): source, targets, what and mode, scope translation, preview, apply. */
export function RightsCopyWizard(props: {
  /** A re-apply to resume at step 5: the operation and its new preview (history). */
  resume?: { preview: CopyPreview; operationId: string };
  onApplied(operation: CopyOperation, awaitingApproval: boolean): void;
}) {
  const t = useT('app');
  const users = useAllUsers();
  const groups = useGroupRecords().data ?? [];
  const usersApi = useUsersApi();
  // U8 (IDN §3): only an administrator changes an administrator, so a non-administrator never targets one.
  const administrator = useIsAdministrator();
  const copy = useRightsCopyApi();
  const queryClient = useQueryClient();
  const idPrefix = useId();
  const [state, setState] = useState<WizardState>(initialState);
  const [step, setStep] = useState<WizardStep>(props.resume === undefined ? 'source' : 'preview');
  const [filter, setFilter] = useState('');
  const [preview, setPreview] = useState<{ preview: CopyPreview; createdAt: number } | undefined>(() =>
    props.resume === undefined ? undefined : { preview: props.resume.preview, createdAt: Date.now() },
  );
  const [reason, setReason] = useState('');
  const sourceGrants = useQuery({
    queryKey: ['users', 'rightsCopy', 'sourceGrants', state.source],
    queryFn: () => usersApi.grants(state.source),
    enabled: state.source !== '',
  });
  const references = useMemo(() => scopeReferences(sourceGrants.data ?? []), [sourceGrants.data]);
  const runPreview = useMutation({
    mutationFn: () =>
      props.resume === undefined
        ? copy.preview(copyRequestOf(administrator ? state : { ...state, skipAdministrators: true }))
        : copy.reapplyPreview(props.resume.operationId),
    onSuccess: (result) => {
      setPreview({ preview: result, createdAt: Date.now() });
      setStep('preview');
    },
  });
  const apply = useMutation({
    mutationFn: () => copy.apply(preview?.preview.previewId ?? '', reason.trim()),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: historyKey });
      await queryClient.invalidateQueries({ queryKey: usersKeys.users });
      props.onApplied(result.operation, result.awaitingApproval);
    },
  });
  const now = useNow(step === 'preview' || step === 'apply');
  const expired = preview === undefined || remaining(preview.createdAt, now) === 0;
  const index = wizardSteps.indexOf(step);
  const set = (patch: Partial<WizardState>) => {
    setState({ ...state, ...patch });
  };
  const ordered = templatesFirst(users.data ?? []);
  const shown = ordered.filter(
    (user) =>
      (administrator || !isProtectedAccount(user)) &&
      (filter === '' || user.displayName.toLowerCase().includes(filter.toLowerCase())),
  );
  const resumed = props.resume !== undefined;
  const next = () => {
    if (step === 'scope' || (step === 'what' && !state.what.includes('grants'))) {
      runPreview.mutate();
      return;
    }
    const following = wizardSteps[index + 1];
    if (following !== undefined) {
      setStep(following);
    }
  };
  const back = () => {
    const previous =
      step === 'preview' && !state.what.includes('grants') ? 'what' : wizardSteps[Math.max(0, index - 1)];
    if (previous !== undefined) {
      setStep(previous);
    }
  };
  return (
    <div className="flex flex-col gap-3" data-testid="rights-copy-wizard">
      <ol className="flex flex-wrap gap-2 text-sm" aria-label={t('config.users.copy.steps')}>
        {wizardSteps.map((name, position) => (
          <li
            key={name}
            {...(name === step ? { 'aria-current': 'step' as const } : {})}
            className={name === step ? 'font-semibold' : 'text-wp-text-muted'}
          >
            {t('config.users.copy.stepLabel', { n: position + 1, name: t(`config.users.copy.step.${name}`) })}
          </li>
        ))}
      </ol>
      <h2 className="text-base font-semibold" data-testid="wizard-step">
        {t(`config.users.copy.step.${step}`)}
      </h2>

      {step === 'source' ? (
        <label className="flex flex-col gap-1 text-sm">
          {t('config.users.copy.source')}
          <select
            className={fieldClass}
            value={state.source}
            onChange={(event) => {
              set({ source: event.target.value, mapping: {} });
            }}
          >
            <option value="">{t('config.users.copy.pickSource')}</option>
            {ordered.map((user) => (
              <option key={user.id} value={user.id}>
                {user.kind === 'template'
                  ? t('config.users.copy.templateOption', { name: user.displayName })
                  : user.displayName}
              </option>
            ))}
          </select>
        </label>
      ) : null}

      {step === 'targets' ? (
        <div className="flex flex-col gap-3">
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-medium">{t('config.users.copy.targetGroups')}</legend>
            {groups.map((group) => (
              <label key={group.id} className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={state.targetGroups.includes(group.id)}
                  onChange={(event) => {
                    set({
                      targetGroups: event.target.checked
                        ? [...state.targetGroups, group.id]
                        : state.targetGroups.filter((other) => other !== group.id),
                    });
                  }}
                />
                {t('config.users.copy.groupOption', { name: group.name, count: group.members.length })}
              </label>
            ))}
          </fieldset>
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-medium">{t('config.users.copy.targetUsers')}</legend>
            <input
              type="search"
              className={fieldClass}
              aria-label={t('config.users.copy.searchUsers')}
              value={filter}
              onChange={(event) => {
                setFilter(event.target.value);
              }}
            />
            {shown
              .filter((user) => user.id !== state.source)
              .map((user) => (
                <label key={user.id} className="flex items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    checked={state.targetUsers.includes(user.id)}
                    onChange={(event) => {
                      set({
                        targetUsers: event.target.checked
                          ? [...state.targetUsers, user.id]
                          : state.targetUsers.filter((other) => other !== user.id),
                      });
                    }}
                  />
                  {user.displayName}
                </label>
              ))}
          </fieldset>
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-medium">{t('config.users.copy.exclusions')}</legend>
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={state.skipAdministrators || !administrator}
                disabled={!administrator}
                onChange={(event) => {
                  set({ skipAdministrators: event.target.checked });
                }}
              />
              {t('config.users.copy.skipAdministrators')}
            </label>
            {administrator ? null : (
              <p className="text-wp-text-muted text-xs" data-testid="administrators-hidden">
                {t('config.users.copy.administratorsHidden')}
              </p>
            )}
            <label className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={state.skipDisabled}
                onChange={(event) => {
                  set({ skipDisabled: event.target.checked });
                }}
              />
              {t('config.users.copy.skipDisabled')}
            </label>
          </fieldset>
          <p className="text-sm" data-testid="target-count">
            {t('config.users.copy.targetCount', {
              users: state.targetUsers.length,
              groups: state.targetGroups.length,
              members: new Set(
                groups.filter((group) => state.targetGroups.includes(group.id)).flatMap((group) => group.members),
              ).size,
            })}
          </p>
        </div>
      ) : null}

      {step === 'what' ? (
        <div className="flex flex-col gap-3">
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-medium">{t('config.users.copy.what')}</legend>
            {copyWhat.map((item) => (
              <label key={item} className="flex items-center gap-2 text-sm">
                <input
                  type="checkbox"
                  checked={state.what.includes(item)}
                  onChange={(event) => {
                    set({
                      what: event.target.checked ? [...state.what, item] : state.what.filter((other) => other !== item),
                    });
                  }}
                />
                {t(`config.users.copy.whatItems.${item}`)}
              </label>
            ))}
          </fieldset>
          <fieldset className="flex flex-col gap-1">
            <legend className="text-sm font-medium">{t('config.users.copy.mode')}</legend>
            {copyModes.map((mode) => (
              <div key={mode} className="flex items-start gap-2 text-sm">
                <input
                  id={`${idPrefix}-${mode}`}
                  type="radio"
                  name="copy-mode"
                  checked={state.mode === mode}
                  onChange={() => {
                    set({ mode });
                  }}
                />
                <label htmlFor={`${idPrefix}-${mode}`} className="flex flex-col">
                  <span>{t(`config.users.copy.modes.${mode}`)}</span>
                  <span className="text-xs text-wp-text-muted" data-testid={`mode-explanation-${mode}`}>
                    {t(`config.users.copy.modeExplanations.${mode}`)}
                  </span>
                </label>
              </div>
            ))}
          </fieldset>
        </div>
      ) : null}

      {step === 'scope' ? (
        <ScopeStep
          references={references}
          mapping={state.mapping}
          onChange={(mapping) => {
            set({ mapping });
          }}
        />
      ) : null}

      {step === 'preview' && preview !== undefined ? (
        <PreviewStep
          preview={preview.preview}
          createdAt={preview.createdAt}
          refreshing={runPreview.isPending}
          onRefresh={() => {
            runPreview.mutate();
          }}
        />
      ) : null}

      {step === 'apply' ? (
        <div className="flex flex-col gap-2">
          <label className="flex flex-col gap-1 text-sm">
            {t('config.users.copy.reason')}
            <textarea
              className={fieldClass}
              value={reason}
              onChange={(event) => {
                setReason(event.target.value);
              }}
            />
          </label>
          {expired ? (
            <p role="alert" className="text-sm text-wp-state-alarm-fg">
              {t('config.users.copy.expired')}
            </p>
          ) : null}
        </div>
      ) : null}

      {runPreview.error === null ? null : <PageError error={runPreview.error} />}
      {apply.error === null ? null : (
        <div className="flex items-center gap-2">
          <PageError error={apply.error} />
          {apply.error instanceof ApiError &&
          (apply.error.code === 'rights.copy.stale_preview' || apply.error.code === 'rights.copy.preview_expired') ? (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                apply.reset();
                runPreview.mutate();
              }}
            >
              {t('config.users.copy.previewAgain')}
            </button>
          ) : null}
        </div>
      )}

      <div className="flex gap-2">
        {index === 0 || (resumed && step === 'preview') ? null : (
          <button type="button" className={buttonClass} onClick={back}>
            {t('config.users.copy.back')}
          </button>
        )}
        {step === 'apply' ? (
          <button
            type="button"
            className={primaryButtonClass}
            disabled={reason.trim() === '' || expired || apply.isPending}
            onClick={() => {
              apply.mutate();
            }}
          >
            {t('config.users.copy.apply')}
          </button>
        ) : step === 'preview' ? (
          <button
            type="button"
            className={primaryButtonClass}
            disabled={expired}
            onClick={() => {
              setStep('apply');
            }}
          >
            {t('config.users.copy.next')}
          </button>
        ) : (
          <button
            type="button"
            className={primaryButtonClass}
            disabled={!stepValid(step, state) || runPreview.isPending}
            onClick={next}
          >
            {step === 'scope' || (step === 'what' && !state.what.includes('grants'))
              ? t('config.users.copy.preview')
              : t('config.users.copy.next')}
          </button>
        )}
      </div>
    </div>
  );
}

/** History: operations newest first, with undo and re-apply (re-apply resumes the wizard at a new preview). */
export function RightsCopyHistory(props: {
  highlight?: string;
  onReapply(preview: CopyPreview, operationId: string): void;
}) {
  const t = useT('app');
  const copy = useRightsCopyApi();
  const queryClient = useQueryClient();
  const userName = useUserNames();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const history = useQuery({ queryKey: historyKey, queryFn: () => copy.history() });
  const undo = useMutation({
    mutationFn: (id: string) => copy.undo(id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: historyKey }),
  });
  const reapply = useMutation({
    mutationFn: async (id: string) => ({ preview: await copy.reapplyPreview(id), id }),
    onSuccess: (result) => {
      props.onReapply(result.preview, result.id);
    },
  });
  return (
    <div className="flex flex-col gap-2" data-testid="rights-copy-history">
      {history.error === null ? null : <PageError error={history.error} />}
      {undo.error === null ? null : <PageError error={undo.error} />}
      {reapply.error === null ? null : <PageError error={reapply.error} />}
      {history.data !== undefined && history.data.items.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.users.copy.noHistory')}</p>
      ) : null}
      <table className="w-full text-sm">
        <thead>
          <tr>
            <th scope="col">{t('config.users.copy.when')}</th>
            <th scope="col">{t('config.users.copy.source')}</th>
            <th scope="col">{t('config.users.copy.mode')}</th>
            <th scope="col">{t('config.users.copy.targets')}</th>
            <th scope="col">{t('config.users.copy.reason')}</th>
            <th scope="col">{t('config.users.copy.actions')}</th>
          </tr>
        </thead>
        <tbody>
          {(history.data?.items ?? []).map((operation) => (
            <tr
              key={operation.id}
              data-testid={`operation-${operation.id}`}
              {...(operation.id === props.highlight ? { 'aria-current': 'true' as const } : {})}
              className={operation.id === props.highlight ? 'bg-wp-accent/15' : ''}
            >
              <td>{formatDateTime(operation.at, { culture, timeZone, style: 'short' })}</td>
              <td>
                <bdi>{userName(operation.source)}</bdi>
              </td>
              <td>{t(`config.users.copy.modes.${operation.mode.toLowerCase()}`)}</td>
              <td>{operation.applied.length}</td>
              <td>
                <bdi>{operation.reason ?? ''}</bdi>
              </td>
              <td className="flex gap-1">
                {operation.undoneBy !== null ? (
                  <span data-testid="undone">{t('config.users.copy.undone')}</span>
                ) : operation.undoOf !== null ? (
                  <span>{t('config.users.copy.isUndo')}</span>
                ) : (
                  <>
                    <button
                      type="button"
                      className={buttonClass}
                      disabled={undo.isPending}
                      onClick={() => {
                        undo.mutate(operation.id);
                      }}
                    >
                      {t('config.users.copy.undo')}
                    </button>
                    <button
                      type="button"
                      className={buttonClass}
                      disabled={reapply.isPending}
                      onClick={() => {
                        reapply.mutate(operation.id);
                      }}
                    >
                      {t('config.users.copy.reapply')}
                    </button>
                  </>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** `/config/rights-copy`: the wizard, the history (`?tab=history&operation=`) and the comparison of two users. */
export function RightsCopyPage() {
  const t = useT('app');
  const [search] = useSearchParams();
  const { navigate } = useTabs();
  const tab = search.get('tab') ?? 'copy';
  const [resume, setResume] = useState<{ preview: CopyPreview; operationId: string; key: number } | undefined>(
    undefined,
  );
  const [result, setResult] = useState<{ operation: CopyOperation; awaitingApproval: boolean } | undefined>(undefined);
  const [wizardKey, setWizardKey] = useState(0);
  const copy = useRightsCopyApi();
  // `?reapply=<operation>` (drift badge's re-apply, UIF §10): step 5 with a new preview of that operation.
  const reapplyId = search.get('reapply');
  const reapplied = useQuery({
    queryKey: ['rightsCopy', 'reapply', reapplyId],
    queryFn: () => copy.reapplyPreview(reapplyId ?? ''),
    enabled: reapplyId !== null && tab === 'copy',
    staleTime: Infinity,
  });
  const resumed =
    resume ??
    (reapplyId !== null && reapplied.data !== undefined
      ? { preview: reapplied.data, operationId: reapplyId, key: -1 }
      : undefined);
  const go = (name: string, extra: Record<string, string> = {}) => {
    const query = new URLSearchParams({ ...(name === 'copy' ? {} : { tab: name }), ...extra }).toString();
    navigate(`/config/rights-copy${query === '' ? '' : `?${query}`}`, { replace: true });
  };
  return (
    <ConfigPage path="/config/rights-copy" title={t('config.sections.rightsCopy')}>
      <div role="tablist" aria-label={t('config.users.copy.tabs')} className="flex gap-1 border-b border-wp-border">
        {['copy', 'history', 'compare'].map((name) => (
          <button
            key={name}
            type="button"
            role="tab"
            aria-selected={tab === name}
            className={tab === name ? 'border-b-2 border-wp-accent px-3 py-1 font-medium' : 'px-3 py-1'}
            onClick={() => {
              go(name);
            }}
          >
            {t(`config.users.copy.tab.${name}`)}
          </button>
        ))}
      </div>
      <div role="tabpanel" aria-label={t(`config.users.copy.tab.${tab}`)}>
        {tab === 'history' ? (
          <RightsCopyHistory
            {...(search.get('operation') === null ? {} : { highlight: search.get('operation') ?? '' })}
            onReapply={(preview, operationId) => {
              setResult(undefined);
              setResume({ preview, operationId, key: Date.now() });
              go('copy');
            }}
          />
        ) : tab === 'compare' ? (
          <CompareUsers />
        ) : result !== undefined ? (
          <div className="flex flex-col gap-2" role="status" data-testid="copy-result">
            <p>
              {result.awaitingApproval
                ? t('config.users.copy.awaitingApproval')
                : t('config.users.copy.applied', { count: result.operation.applied.length })}
            </p>
            {result.awaitingApproval && result.operation.awaitingDraft !== null ? (
              <TabLink to={draftRoute(result.operation.awaitingDraft)}>{t('config.users.copy.openDraft')}</TabLink>
            ) : (
              <TabLink to={`/config/rights-copy?tab=history&operation=${encodeURIComponent(result.operation.id)}`}>
                {t('config.users.copy.openOperation')}
              </TabLink>
            )}
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setResult(undefined);
                setResume(undefined);
                setWizardKey(wizardKey + 1);
                if (reapplyId !== null) {
                  go('copy');
                }
              }}
            >
              {t('config.users.copy.newCopy')}
            </button>
          </div>
        ) : reapplyId !== null && resume === undefined && reapplied.data === undefined ? (
          reapplied.error === null ? (
            <p className="text-wp-text-muted">{t('config.users.copy.loadingPreview')}</p>
          ) : (
            <PageError error={reapplied.error} />
          )
        ) : (
          <RightsCopyWizard
            key={resumed?.key ?? `fresh-${String(wizardKey)}`}
            {...(resumed === undefined
              ? {}
              : { resume: { preview: resumed.preview, operationId: resumed.operationId } })}
            onApplied={(operation, awaitingApproval) => {
              setResult({ operation, awaitingApproval });
            }}
          />
        )}
      </div>
    </ConfigPage>
  );
}
