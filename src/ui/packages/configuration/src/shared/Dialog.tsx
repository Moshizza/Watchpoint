import { useT } from '@watchpoint/i18n';
import { useEffect, useId, useRef, type ReactNode } from 'react';

const tabbable = ['input', 'textarea', 'select', 'button', '[tabindex]:not([tabindex="-1"])']
  .map((selector) => `${selector}:not(:disabled)`)
  .concat('a[href]')
  .join(', ');

/** A modal dialog of the configuration side: labelled, Escape closes it, focus moves into it, stays in it and comes back after. */
export function Dialog(props: {
  title: string;
  onClose: () => void;
  children: ReactNode;
  footer?: ReactNode;
  testId?: string;
  wide?: boolean;
}) {
  const t = useT('app');
  const titleId = useId();
  const panel = useRef<HTMLDivElement>(null);
  const { onClose } = props;
  useEffect(() => {
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : undefined;
    const first = panel.current?.querySelector<HTMLElement>('input, textarea, select, button:not([data-close])');
    (first ?? panel.current)?.focus();
    return () => {
      previous?.focus();
      // What opened the dialog may be gone or disabled by now: the page's title rather than nowhere.
      if (document.activeElement === null || document.activeElement === document.body) {
        document.querySelector<HTMLElement>('[data-page-title]')?.focus();
      }
    };
  }, []);
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.stopPropagation();
        onClose();
      }
      // A modal dialog keeps Tab: from its last control to its first, and back.
      if (event.key === 'Tab' && panel.current !== null) {
        const controls = [...panel.current.querySelectorAll<HTMLElement>(tabbable)];
        const at = document.activeElement;
        const [from, to] = event.shiftKey ? [controls[0], controls.at(-1)] : [controls.at(-1), controls[0]];
        if (at === from || at === panel.current || at === document.body) {
          event.preventDefault();
          to?.focus();
        }
      }
    };
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('keydown', onKey);
    };
  }, [onClose]);
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/50">
      <div
        ref={panel}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        data-testid={props.testId}
        tabIndex={-1}
        className={`flex max-h-[90vh] w-full flex-col gap-3 overflow-auto rounded border border-wp-border bg-wp-surface p-4 text-wp-text ${props.wide === true ? 'max-w-4xl' : 'max-w-lg'}`}
      >
        <header className="flex items-center justify-between gap-2">
          <h2 id={titleId} className="text-base font-semibold">
            {props.title}
          </h2>
          <button type="button" data-close onClick={onClose} aria-label={t('dialog.close')} className="px-2">
            ×
          </button>
        </header>
        <div className="flex flex-col gap-3">{props.children}</div>
        {props.footer === undefined ? null : <footer className="flex justify-end gap-2">{props.footer}</footer>}
      </div>
    </div>
  );
}

/** Classes of the dialogs' and bars' buttons. */
export const buttonClass = 'rounded border border-wp-border px-3 py-1 text-sm disabled:opacity-50';
export const primaryButtonClass = `${buttonClass} bg-wp-state-normal-bg font-medium`;
