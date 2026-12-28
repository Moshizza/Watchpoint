import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useErrorText } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import type { useSoftLock } from './useSoftLock.ts';

/** Why the object cannot be changed now: who holds its soft lock, with the way to take it over, or that there is none (UIF §5.8). */
export function LockBanner(props: { lock: ReturnType<typeof useSoftLock>; onError(error: unknown): void }) {
  const t = useT('app');
  const errorText = useErrorText();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const breakLocks = usePermission('config.locks.break');
  const [takingOver, setTakingOver] = useState(false);
  const [reason, setReason] = useState('');
  const { lock, onError } = props;
  return (
    <>
      {lock.state.kind === 'other' ? (
        <div role="status" data-testid="lock-banner" className="flex items-center gap-2 text-sm">
          <span>
            {t('config.locks.heldBy', {
              user: lock.state.lock.userName ?? lock.state.lock.user,
              since: formatDateTime(lock.state.lock.acquiredAt, { culture, timeZone, style: 'short' }),
            })}
          </span>
          {breakLocks.allowed ? (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setTakingOver(true);
              }}
            >
              {t('config.locks.takeOver')}
            </button>
          ) : null}
        </div>
      ) : null}
      {lock.state.kind === 'elsewhere' ? (
        <div role="status" data-testid="lock-elsewhere" className="flex items-center gap-2 text-sm">
          <span>{t('config.locks.elsewhere')}</span>
          <button type="button" className={buttonClass} onClick={lock.goOn}>
            {t('config.locks.goOn')}
          </button>
        </div>
      ) : null}
      {lock.state.kind === 'failed' ? (
        <p role="status" data-testid="lock-missing" className="text-sm">
          {t('config.locks.missing')} {errorText(lock.state.error).title}
        </p>
      ) : null}
      <ConfirmDialog
        open={takingOver}
        onOpenChange={setTakingOver}
        onConfirm={() => void lock.takeOver(reason.trim()).catch(onError)}
        title={t('config.locks.takeOverTitle')}
        description={t('config.locks.takeOverText')}
        confirmLabel={t('config.locks.takeOver')}
        confirmDisabled={reason.trim() === ''}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('config.locks.reason')}
          <textarea
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          />
        </label>
      </ConfirmDialog>
    </>
  );
}
