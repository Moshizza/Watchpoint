import * as Dialog from '@radix-ui/react-dialog';
import { useCulture, useT } from '@watchpoint/i18n';
import { AlertTriangle } from 'lucide-react';
import { useRef, type ReactNode } from 'react';
import { Button } from './Button.tsx';
import { giveBackFocus, originOf, type Origin } from './Popups.tsx';

export interface ConfirmDialogProps {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onConfirm: () => void;
  title: string;
  description: ReactNode;
  confirmLabel?: string;
  cancelLabel?: string;
  /** Something is lost or hard to undo: a warning sign goes with the question. */
  isDestructive?: boolean;
  /** Extra content between the description and the buttons (e.g. a reason field). */
  children?: ReactNode;
  /** Disables the confirm button (e.g. while a mandatory reason is empty). */
  confirmDisabled?: boolean;
  /**
   * What has the focus after it is closed, where that is not what had it before: a dialog around it goes before the element
   * itself, which may be disabled by then.
   */
  returnFocusTo?: () => HTMLElement | null | undefined;
}

export function ConfirmDialog({
  open,
  onOpenChange,
  onConfirm,
  title,
  description,
  confirmLabel,
  cancelLabel,
  isDestructive = false,
  children,
  confirmDisabled = false,
  returnFocusTo,
}: ConfirmDialogProps) {
  const { dir } = useCulture();
  const t = useT('app');
  const origin = useRef<Origin>(originOf(null));

  const cLabel = confirmLabel ?? t('dialog.confirm');
  const canLabel = cancelLabel ?? t('dialog.cancel');

  return (
    <Dialog.Root open={open} onOpenChange={onOpenChange}>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-black/60" />
        <Dialog.Content
          dir={dir}
          data-testid="confirm-dialog"
          onOpenAutoFocus={() => {
            origin.current = originOf(document.activeElement);
          }}
          onCloseAutoFocus={(event) => {
            const wanted = returnFocusTo?.();
            giveBackFocus(event, wanted == null ? origin.current : originOf(wanted));
          }}
          className="fixed inset-0 z-50 m-auto flex h-fit max-h-[90dvh] w-[calc(100%-2rem)] max-w-md flex-col gap-4 overflow-auto rounded-lg border border-wp-control bg-wp-surface p-6 text-wp-text shadow-lg outline-none"
        >
          <div className="flex items-start gap-3.5">
            {isDestructive && (
              <span
                data-testid="destructive-sign"
                className="flex size-10 shrink-0 items-center justify-center rounded-lg bg-wp-state-warning-fill text-wp-state-warning-on"
              >
                <AlertTriangle className="size-5" aria-hidden="true" />
              </span>
            )}
            <div className="min-w-0 flex-1">
              <Dialog.Title className="mb-2 text-lg leading-snug font-semibold">{title}</Dialog.Title>
              <Dialog.Description className="text-sm text-wp-text-muted">{description}</Dialog.Description>
            </div>
          </div>

          {children}

          <div className="flex flex-wrap justify-end gap-2 pt-2">
            <Button data-testid="dialog-cancel" onClick={() => onOpenChange(false)}>
              {canLabel}
            </Button>
            <Button
              variant="primary"
              data-testid="dialog-confirm"
              disabled={confirmDisabled}
              onClick={() => {
                onConfirm();
                onOpenChange(false);
              }}
            >
              {cLabel}
            </Button>
          </div>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
