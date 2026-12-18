import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { nameText } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { DiffView } from './DiffView.tsx';
import { useDrafts } from './DraftProvider.tsx';

export const approvalsKey = ['config', 'approvals'] as const;

/** One draft awaiting approval: its diff, approve, reject with a reason; never approvable by its requester (UIF §5.5). */
function ApprovalItem(props: { id: string; onDone: () => void }) {
  const t = useT('app');
  const { api } = useDrafts();
  const { auth } = useOperation();
  const draft = useQuery({ queryKey: ['config', 'approval', props.id], queryFn: () => api.getDraft(props.id) });
  const [rejecting, setRejecting] = useState(false);
  const [reason, setReason] = useState('');
  const [error, setError] = useState<unknown>(undefined);
  if (draft.error !== null) {
    return <PageError error={draft.error} />;
  }
  if (draft.data === undefined) {
    return null;
  }
  const mine = draft.data.approval?.requestedBy === auth.session?.user?.id;
  const act = async (action: () => Promise<unknown>) => {
    try {
      setError(undefined);
      await action();
      props.onDone();
    } catch (failure) {
      setError(failure);
    }
  };
  return (
    <div data-testid="approval-item" className="flex flex-col gap-2">
      <DiffView draft={draft.data} readOnly />
      {error === undefined ? null : <PageError error={error} />}
      <div className="flex gap-2">
        {mine ? (
          <p className="text-sm text-wp-text-muted">{t('config.approval.own')}</p>
        ) : (
          <>
            <button type="button" className={primaryButtonClass} onClick={() => void act(() => api.approve(props.id))}>
              {t('config.approval.approve')}
            </button>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setRejecting(true);
              }}
            >
              {t('config.approval.reject')}
            </button>
          </>
        )}
      </div>
      <ConfirmDialog
        open={rejecting}
        onOpenChange={setRejecting}
        onConfirm={() => void act(() => api.reject(props.id, reason.trim()))}
        title={t('config.approval.rejectTitle')}
        description={t('config.approval.rejectText')}
        confirmLabel={t('config.approval.reject')}
        confirmDisabled={reason.trim() === ''}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('config.approval.reason')}
          <textarea
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          />
        </label>
      </ConfirmDialog>
    </div>
  );
}

/** Drafts awaiting approval, for `config.approve` holders (UIF §5.5). */
export function ApprovalPanel() {
  const t = useT('app');
  const { culture } = useCulture();
  const { api } = useDrafts();
  const queryClient = useQueryClient();
  const list = useQuery({ queryKey: approvalsKey, queryFn: () => api.listVisibleDrafts() });
  const [open, setOpen] = useState<string | undefined>(undefined);
  const waiting = (list.data?.items ?? []).filter((item) => item.status === 'awaitingApproval');
  return (
    <section aria-label={t('config.approval.title')} data-testid="approval-panel" className="flex flex-col gap-2">
      <h2 className="font-semibold">{t('config.approval.title')}</h2>
      {list.error === null ? null : <PageError error={list.error} />}
      {list.isSuccess && waiting.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.approval.none')}</p>
      ) : null}
      <ul className="flex flex-col gap-2">
        {waiting.map((item) => (
          <li key={item.id} className="rounded border border-wp-border p-2">
            <button
              type="button"
              aria-expanded={open === item.id}
              className="font-medium underline"
              onClick={() => {
                setOpen(open === item.id ? undefined : item.id);
              }}
            >
              {nameText(item.name, culture)}
            </button>
            {open === item.id ? (
              <ApprovalItem
                id={item.id}
                onDone={() => {
                  setOpen(undefined);
                  void queryClient.invalidateQueries({ queryKey: approvalsKey });
                }}
              />
            ) : null}
          </li>
        ))}
      </ul>
    </section>
  );
}
