import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useEffect, useRef, useState, type ReactNode } from 'react';

/** Leaving a page with unsaved changes asks first (UIF §6). The answer is the question, to show in the page. */
export function useLeaveGuard(dirty: boolean): ReactNode {
  const t = useT('app');
  const { setLeaveGuard } = useTabs();
  const [leaving, setLeaving] = useState<(() => void) | undefined>(undefined);
  const dirtyRef = useRef(dirty);
  useEffect(() => {
    dirtyRef.current = dirty;
  });
  useEffect(
    () =>
      setLeaveGuard((proceed) => {
        if (!dirtyRef.current) {
          return true;
        }
        setLeaving(() => proceed);
        return false;
      }),
    [setLeaveGuard],
  );
  useEffect(() => {
    if (!dirty) {
      return undefined;
    }
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault();
    };
    window.addEventListener('beforeunload', warn);
    return () => {
      window.removeEventListener('beforeunload', warn);
    };
  }, [dirty]);
  return (
    <ConfirmDialog
      open={leaving !== undefined}
      onOpenChange={(open) => {
        if (!open) {
          setLeaving(undefined);
        }
      }}
      onConfirm={() => {
        const proceed = leaving;
        setLeaving(undefined);
        dirtyRef.current = false;
        proceed?.();
      }}
      title={t('config.editor.leaveTitle')}
      description={t('config.editor.leaveText')}
      confirmLabel={t('config.editor.leave')}
      isDestructive
    />
  );
}
