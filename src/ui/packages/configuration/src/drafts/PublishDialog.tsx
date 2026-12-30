import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { StepUpDialog, TabLink, useOperation } from '@watchpoint/operation';
import { DateTimeInput } from '@watchpoint/ui';
import { useState } from 'react';
import { stepUpInvalid, stepUpRequired, type Draft, type PublishOutcome } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { Dialog, buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { ObjectUsers } from '../shared/ObjectUsers.tsx';
import { useCodeText } from '../shared/problems.ts';
import { ConflictResolver } from './ConflictResolver.tsx';
import { useDrafts } from './DraftProvider.tsx';

/** The caller's time zone: the profile's, else the system's (scheduled publishes are entered in it, UIF §5.4). */
export function useUserTimeZone(): string {
  const { auth } = useOperation();
  const zone = auth.session?.user?.['timeZone'];
  return typeof zone === 'string' && zone !== '' ? zone : Intl.DateTimeFormat().resolvedOptions().timeZone;
}

const publishConflict = (error: unknown) => error instanceof ApiError && error.code === 'config.publish.conflict';

/** The database went away at the very end: nobody knows yet whether it is published, so nothing here calls it failed. */
const publishUnconfirmed = (error: unknown) => error instanceof ApiError && error.code === 'config.publish.unconfirmed';

type Result = { kind: 'outcome'; outcome: PublishOutcome } | { kind: 'failed'; error: unknown };

/**
 * Publishes the active draft (UIF §5.4): comment (required when the site says so), now or at a date-time, the types
 * needing approval, the blocking errors and the warnings to acknowledge; then the result. When the server asks for it
 * (CFG §7.1), the user confirms their identity first; cancelled or refused, the form is as it was. When others published
 * the same objects meanwhile, their changes are taken into the draft from here, and the form comes back.
 */
export function PublishDialog(props: { draft: Draft; onClose: () => void }) {
  const t = useT('app');
  const codeText = useCodeText();
  const { api, typeOf, reload, select } = useDrafts();
  const timeZone = useUserTimeZone();
  const settings = useQuery({ queryKey: ['config', 'settings'], queryFn: () => api.settings() });
  const [comment, setComment] = useState('');
  const [schedule, setSchedule] = useState(false);
  const [at, setAt] = useState(() => new Date(Date.now() + 3_600_000));
  const [acknowledged, setAcknowledged] = useState(false);
  const [busy, setBusy] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const [refused, setRefused] = useState<unknown>(undefined);
  const [result, setResult] = useState<Result | undefined>(undefined);
  // The entries changed by others meanwhile that are still to be merged.
  const [merging, setMerging] = useState<string[]>([]);
  const { draft } = props;

  const errors = draft.problems.filter((problem) => problem.severity === 'error');
  const warnings = draft.problems.filter((problem) => problem.severity === 'warning');
  const types = [...new Set(draft.entries.map((entry) => entry.ref.type))];
  const needApproval = types.filter((type) => settings.data?.approvalRequiredFor.includes(type) ?? false);
  const commentRequired = settings.data?.publishCommentRequired ?? false;
  const blocked =
    errors.length > 0 ||
    (warnings.length > 0 && !acknowledged) ||
    (commentRequired && comment.trim() === '') ||
    settings.isLoading ||
    busy;
  const typeName = (type: string) => {
    const known = typeOf(type);
    return known === undefined ? type : t(known.labelKey);
  };

  const publish = async (stepUpToken?: string) => {
    setBusy(true);
    setConfirming(false);
    setRefused(undefined);
    try {
      const outcome = await api.publish(draft, {
        ...(comment.trim() === '' ? {} : { comment: comment.trim() }),
        ...(schedule ? { publishAt: at.toISOString() } : {}),
        ...(stepUpToken === undefined ? {} : { stepUpToken }),
      });
      setResult({ kind: 'outcome', outcome });
      if (outcome.status === 'published') {
        select(undefined);
      } else {
        await reload();
      }
    } catch (error) {
      if (stepUpRequired(error) && stepUpToken === undefined) {
        setConfirming(true);
        return;
      }
      if (stepUpRequired(error) || stepUpInvalid(error)) {
        setRefused(error);
        return;
      }
      setResult({ kind: 'failed', error });
      await reload();
    } finally {
      setBusy(false);
    }
  };

  const merge = async () => {
    try {
      const diff = await api.diff(draft.id);
      const changed = diff.items.filter((item) => item.changedMeanwhile).map((item) => item.entryId);
      setMerging(changed);
      if (changed.length === 0) {
        // Somebody undid it meanwhile: nothing is left to take over, back to the form.
        setResult(undefined);
      }
    } catch (error) {
      setResult({ kind: 'failed', error });
    }
  };

  const [next] = merging;
  if (next !== undefined) {
    return (
      <ConflictResolver
        key={next}
        draft={draft}
        entryId={next}
        onClose={() => {
          setMerging([]);
        }}
        onResolved={() => {
          const left = merging.slice(1);
          setMerging(left);
          if (left.length === 0) {
            setResult(undefined);
          }
        }}
      />
    );
  }

  // In place of the form, which keeps what was typed.
  if (confirming) {
    return (
      <StepUpDialog
        open
        description={t('config.publish.stepUp')}
        onCancel={() => {
          setConfirming(false);
        }}
        onVerified={(token) => void publish(token)}
      />
    );
  }

  if (result !== undefined) {
    return (
      <Dialog
        title={t('config.publish.title')}
        onClose={props.onClose}
        testId="publish-dialog"
        footer={
          <>
            <button type="button" className={buttonClass} onClick={props.onClose}>
              {t('dialog.close')}
            </button>
            {result.kind === 'failed' && publishConflict(result.error) ? (
              <button type="button" className={primaryButtonClass} onClick={() => void merge()}>
                {t('config.publish.merge')}
              </button>
            ) : null}
          </>
        }
      >
        <div data-testid="publish-result" role="status">
          {result.kind === 'failed' ? (
            <>
              {publishUnconfirmed(result.error) ? null : <p>{t('config.publish.failed')}</p>}
              <PageError error={result.error} />
              {result.error instanceof ApiError && result.error.status === 422 ? (
                <ul className="list-disc ps-5 text-sm">
                  {draft.problems.map((problem, index) => (
                    <li key={index}>
                      {codeText(problem.code, problem.args)}
                      <ObjectUsers args={problem.args} />
                    </li>
                  ))}
                </ul>
              ) : null}
            </>
          ) : result.outcome.status === 'published' ? (
            <p>
              <TabLink to={`/config/versions/${String(result.outcome.version)}`}>
                {t('config.publish.published', { version: result.outcome.version })}
              </TabLink>
            </p>
          ) : result.outcome.status === 'awaitingApproval' ? (
            <p>{t('config.publish.awaitingApproval')}</p>
          ) : (
            <p>{t('config.publish.scheduled')}</p>
          )}
        </div>
      </Dialog>
    );
  }

  return (
    <Dialog
      title={t('config.publish.title')}
      onClose={props.onClose}
      testId="publish-dialog"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.cancel')}
          </button>
          <button type="button" className={primaryButtonClass} disabled={blocked} onClick={() => void publish()}>
            {schedule ? t('config.publish.schedule') : t('config.publish.now')}
          </button>
        </>
      }
    >
      {refused === undefined ? null : <PageError error={refused} />}
      <label className="flex flex-col gap-1 text-sm">
        <span>
          {t('config.publish.comment')}
          {commentRequired ? <span className="text-wp-state-alarm-fg"> *</span> : null}
        </span>
        <textarea
          value={comment}
          required={commentRequired}
          onChange={(event) => {
            setComment(event.target.value);
          }}
          className="rounded border border-wp-border bg-wp-surface px-2 py-1"
        />
      </label>
      <fieldset className="flex flex-col gap-1 text-sm">
        <legend className="sr-only">{t('config.publish.when')}</legend>
        <label className="flex items-center gap-2">
          <input
            type="radio"
            name="publish-when"
            checked={!schedule}
            onChange={() => {
              setSchedule(false);
            }}
          />
          {t('config.publish.nowOption')}
        </label>
        <label className="flex items-center gap-2">
          <input
            type="radio"
            name="publish-when"
            checked={schedule}
            onChange={() => {
              setSchedule(true);
            }}
          />
          {t('config.publish.atOption')}
        </label>
        {schedule ? <DateTimeInput value={at} onChange={setAt} timeZone={timeZone} /> : null}
      </fieldset>
      {needApproval.length > 0 ? (
        <p data-testid="publish-approval" className="text-sm">
          {t('config.publish.approvalRequired', { types: needApproval.map(typeName).join(', ') })}
        </p>
      ) : null}
      {errors.length > 0 ? (
        <section data-testid="publish-errors" className="text-sm text-wp-state-alarm-fg">
          <p>{t('config.publish.blocked', { count: errors.length })}</p>
          <ul className="list-disc ps-5">
            {errors.map((problem, index) => (
              <li key={index}>
                {codeText(problem.code, problem.args)}
                <ObjectUsers args={problem.args} />
              </li>
            ))}
          </ul>
        </section>
      ) : null}
      {warnings.length > 0 ? (
        <section data-testid="publish-warnings" className="text-sm">
          <ul className="list-disc ps-5">
            {warnings.map((problem, index) => (
              <li key={index}>
                {codeText(problem.code, problem.args)}
                <ObjectUsers args={problem.args} />
              </li>
            ))}
          </ul>
          <label className="flex items-center gap-2">
            <input
              type="checkbox"
              checked={acknowledged}
              onChange={(event) => {
                setAcknowledged(event.target.checked);
              }}
            />
            {t('config.publish.acknowledge', { count: warnings.length })}
          </label>
        </section>
      ) : null}
    </Dialog>
  );
}
