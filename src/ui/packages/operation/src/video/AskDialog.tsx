import { ConfirmDialog, type ConfirmDialogProps } from '@watchpoint/ui';
import { useRef } from 'react';
import { useErrorText } from '../shared/errors.ts';

/** A dialog that stays open until its question is answered: the button asks, and a refusal is said in it. */
export function AskDialog(
  props: Omit<ConfirmDialogProps, 'open' | 'onOpenChange' | 'onConfirm'> & {
    error?: unknown;
    onAsk(): void;
    onClose(): void;
  },
) {
  const { error, onAsk, onClose, children, ...rest } = props;
  const errorText = useErrorText();
  const asking = useRef(false);
  return (
    <ConfirmDialog
      {...rest}
      open
      onConfirm={() => {
        asking.current = true;
        onAsk();
      }}
      onOpenChange={(open) => {
        if (!open && !asking.current) {
          onClose();
        }
        asking.current = false;
      }}
    >
      {children}
      {error !== undefined && error !== null && (
        <p role="alert" className="text-sm text-wp-state-alarm">
          {errorText(error).title}
        </p>
      )}
    </ConfirmDialog>
  );
}
