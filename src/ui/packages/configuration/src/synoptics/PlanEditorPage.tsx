import { useCulture, useT } from '@watchpoint/i18n';
import { useErrorText, useTabs } from '@watchpoint/operation';
import { createDrawSchedule, pick } from '@watchpoint/operation/synoptics';
import { DeviceStateProvider, createDeviceStateManager, useLiveClient } from '@watchpoint/live';
import { ConfirmDialog } from '@watchpoint/ui';
import { useCallback, useEffect, useMemo, useState, useSyncExternalStore, type ReactNode } from 'react';
import { useParams } from 'react-router';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { LockBanner } from '../forms/LockBanner.tsx';
import { useSoftLock } from '../forms/useSoftLock.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { PlanEditor } from './PlanEditor.tsx';
import { copyName } from './commands.ts';
import { planRoute, usePlanRead } from './planApi.ts';
import { createPlan, planType, writePlan } from './planStore.ts';
import type { SaveStatus } from './saver.ts';
import { createSession, type Session } from './session.ts';

/** `/config/synoptics/{id}`: the editor of a plan (spec SYN §9). */
export function PlanEditorPage() {
  const { id = '' } = useParams();
  const live = useLiveClient();
  const manager = useMemo(
    () => createDeviceStateManager({ client: live, debounceMs: 200, requestFrame: createDrawSchedule() }),
    [live],
  );
  return (
    <DeviceStateProvider manager={manager}>
      {/* The drawing takes the room between the tabs and the draft bar, so that both stay in sight. */}
      <div className="h-[calc(100%-6.5rem)] min-h-96">
        <OnePlan key={id} id={id} />
      </div>
    </DeviceStateProvider>
  );
}

function OnePlan({ id }: { id: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { api, draft, draftId, update, savesBy } = useDrafts();
  const { navigate } = useTabs();
  const ref = useMemo(() => ({ type: planType, id }), [id]);
  const read = usePlanRead(id);
  const edit = usePermission('config.synoptics.edit');
  const [error, setError] = useState<unknown>(undefined);
  const [session] = useState(() =>
    createSession((target, document, known) => writePlan(api, ref, target, document, known, update)),
  );
  const { model, status, unreadable } = useSyncExternalStore(session.subscribe, session.state);
  const { data, refetch } = read;
  useEffect(() => {
    if (data !== undefined) {
      session.read(data);
    }
  }, [session, data]);
  useEffect(
    () => () => {
      session.close();
    },
    [session],
  );
  useEffect(() => savesBy(session.save), [savesBy, session]);

  const isOpen = draft?.status === 'open';
  const readAgain = useCallback(async () => {
    await refetch();
  }, [refetch]);
  const lock = useSoftLock(ref, isOpen && edit.allowed, readAgain);
  const entry = draft?.entries.find((e) => e.ref.type === planType && e.ref.id === id);
  const isDeleted = entry?.operation === 'delete';
  const isMap = model?.document.kind === 'map';
  const readOnly =
    !isOpen ||
    !edit.allowed ||
    isDeleted ||
    isMap ||
    data?.target?.draftId !== draftId ||
    // Only who holds the lock writes: without an answer that confirms it somebody else may be at work.
    lock.state.kind !== 'mine';
  useEffect(() => {
    session.pause(readOnly);
  }, [session, readOnly]);
  const leaving = useSaveOnLeave(session, status);

  const problems = useMemo(
    () => (draft?.problems ?? []).filter((p) => p.object?.type === planType && p.object.id === id),
    [draft, id],
  );
  const attempt = async (action: () => Promise<void>) => {
    try {
      setError(undefined);
      await action();
    } catch (failure) {
      setError(failure);
    }
  };
  const keep = () =>
    attempt(async () => {
      if (draft !== undefined && entry !== undefined) {
        update(await api.removeEntry(draft, entry.entryId));
        await refetch();
      }
    });
  /** After a conflict: the work here becomes a plan of its own, and nobody's is lost. */
  const keepAsCopy = () =>
    attempt(async () => {
      if (draft === undefined || model === undefined) {
        return;
      }
      const copy = crypto.randomUUID();
      const name = copyName(model.document.name, (text) => t('config.synoptics.copyName', { name: text }));
      update(await createPlan(api, draft.id, { ...model.document, id: copy, name }));
      session.takeTheirs();
      navigate(planRoute(copy));
    });

  const title = model === undefined ? t('config.synoptics.type') : pick(model.document.name, culture);
  const unsaved = status.kind !== 'saved';
  return (
    <ConfigPage path="/config/synoptics" title={title} error={model === undefined ? read.error : undefined}>
      {error === undefined ? null : <PageError error={error} />}
      {isDeleted ? (
        <div role="status" className="flex items-center gap-2 text-sm">
          {t('config.editor.deletedInDraft')}
          <button type="button" className={buttonClass} onClick={() => void keep()}>
            {t('config.editor.keep')}
          </button>
        </div>
      ) : null}
      {!isOpen && edit.allowed ? (
        <p role="status" className="text-sm text-wp-text-muted">
          {t(unsaved ? 'config.synoptics.draftGone' : 'config.editor.needsDraft')}
        </p>
      ) : null}
      {isMap ? <p role="status">{t('config.synoptics.mapLater')}</p> : null}
      <LockBanner lock={lock} onError={setError} />
      {lock.state.kind === 'other' && unsaved ? <p role="status">{t('config.synoptics.waitsForLock')}</p> : null}
      {status.kind === 'conflict' ? (
        <div role="alert" data-testid="plan-conflict" className="flex flex-wrap items-center gap-2 text-sm">
          <span>{t('config.synoptics.conflict')}</span>
          <button type="button" className={buttonClass} disabled={!isOpen} onClick={() => void keepAsCopy()}>
            {t('config.synoptics.keepAsCopy')}
          </button>
          <button type="button" className={buttonClass} onClick={session.takeTheirs}>
            {t('config.synoptics.takeTheirs')}
          </button>
        </div>
      ) : null}
      {unreadable && !isDeleted ? <p role="alert">{t('synoptics.unreadable')}</p> : null}
      {model === undefined && read.isPending ? <p role="status">{t('synoptics.loading')}</p> : null}
      {model === undefined || isDeleted ? null : (
        <PlanEditor
          session={session}
          model={model}
          readOnly={readOnly}
          problems={problems}
          saving={isOpen && edit.allowed ? <Saving status={status} onSave={() => void session.save()} /> : null}
        />
      )}
      {leaving}
    </ConfigPage>
  );
}

/** What became of the work, in words, and the button to save now. */
function Saving({ status, onSave }: { status: SaveStatus; onSave(): void }) {
  const t = useT('app');
  const errorText = useErrorText();
  return (
    <>
      <span role="status" data-testid="save-status" data-status={status.kind}>
        {t(`config.synoptics.save.${status.kind}`)}
        {status.kind === 'failed' ? ` ${errorText(status.error).title}` : ''}
      </span>
      <button
        type="button"
        className={buttonClass}
        disabled={status.kind !== 'unsaved' && status.kind !== 'failed'}
        onClick={onSave}
      >
        {t('form.save')}
      </button>
    </>
  );
}

/** Leaving saves first, and asks only when that is not possible (spec SYN §9.1). The answer is the question. */
function useSaveOnLeave(session: Session, status: SaveStatus): ReactNode {
  const t = useT('app');
  const { setLeaveGuard } = useTabs();
  const [proceed, setProceed] = useState<(() => void) | undefined>(undefined);
  const unsaved = status.kind !== 'saved';
  useEffect(
    () =>
      setLeaveGuard((go) => {
        if (session.state().status.kind === 'saved') {
          return true;
        }
        void session.save().then((saved) => {
          if (saved) {
            go();
          } else {
            setProceed(() => go);
          }
        });
        return false;
      }),
    [setLeaveGuard, session],
  );
  useEffect(() => {
    if (!unsaved) {
      return undefined;
    }
    // Closing the window cannot wait for an answer: it is asked, and saved meanwhile.
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      void session.save();
    };
    window.addEventListener('beforeunload', warn);
    return () => {
      window.removeEventListener('beforeunload', warn);
    };
  }, [unsaved, session]);
  return (
    <ConfirmDialog
      open={proceed !== undefined}
      onOpenChange={(open) => {
        if (!open) {
          setProceed(undefined);
        }
      }}
      onConfirm={() => {
        const go = proceed;
        setProceed(undefined);
        go?.();
      }}
      title={t('config.editor.leaveTitle')}
      description={t('config.synoptics.leaveText')}
      confirmLabel={t('config.editor.leave')}
      isDestructive
    />
  );
}
