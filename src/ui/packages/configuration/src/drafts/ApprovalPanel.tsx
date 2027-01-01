import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { Button, Card, ConfirmDialog, Field, TextArea } from '@watchpoint/ui';
import { ChevronDown, ChevronRight } from 'lucide-react';
import { useState } from 'react';
import { nameText } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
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
    <div data-testid="approval-item" className="flex w-full flex-col gap-2">
      <DiffView draft={draft.data} readOnly />
      {error === undefined ? null : <PageError error={error} />}
      <div className="flex gap-2">
        {mine ? (
          <p className="text-sm text-wp-text-muted">{t('config.approval.own')}</p>
        ) : (
          <>
            <Button variant="primary" onClick={() => void act(() => api.approve(props.id))}>
              {t('config.approval.approve')}
            </Button>
            <Button
              onClick={() => {
                setRejecting(true);
              }}
            >
              {t('config.approval.reject')}
            </Button>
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
        <Field label={t('config.approval.reason')}>
          <TextArea
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
          />
        </Field>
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
    <div data-testid="approval-panel">
      <Card title={t('config.approval.title')}>
        {list.error === null ? null : <PageError error={list.error} />}
        {list.isSuccess && waiting.length === 0 ? (
          <p className="text-wp-text-muted">{t('config.approval.none')}</p>
        ) : null}
        <ul className="flex flex-col gap-2">
          {waiting.map((item) => (
            <li key={item.id} className="flex flex-col items-start gap-2 rounded border border-wp-border p-2">
              <Button
                variant="quiet"
                size="sm"
                icon={
                  open === item.id ? (
                    <ChevronDown aria-hidden="true" />
                  ) : (
                    <ChevronRight className="rtl:-scale-x-100" aria-hidden="true" />
                  )
                }
                aria-expanded={open === item.id}
                onClick={() => {
                  setOpen(open === item.id ? undefined : item.id);
                }}
              >
                {nameText(item.name, culture)}
              </Button>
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
      </Card>
    </div>
  );
}
