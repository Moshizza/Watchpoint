import { useT } from '@watchpoint/i18n';
import { useId, type ReactNode } from 'react';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { NewElement } from './drawing.ts';

/** What every dialog for a new element gets: the element as drawn, to be given what it still needs. */
export interface AddProps {
  readonly element: NewElement;
  /** The plan cannot be changed now: what was entered stays here. */
  readonly disabled: boolean;
  /** The element is on the plan already: the dialog begins with what it is. */
  readonly changing?: boolean;
  onAdd(element: NewElement): void;
  onClose(): void;
}

/** Asks for what a new element needs before it is on the plan. */
export function AddDialog(props: {
  title: string;
  /** What the button says that ends it; without one that something is added. */
  confirm?: string | undefined;
  /** Everything it needs is there. */
  ready: boolean;
  /** The plan cannot be changed now. */
  disabled: boolean;
  onSubmit(): void;
  onClose(): void;
  children: ReactNode;
}) {
  const t = useT('app');
  const form = useId();
  const ready = props.ready && !props.disabled;
  return (
    <Dialog
      title={props.title}
      onClose={props.onClose}
      testId="add-dialog"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('form.cancel')}
          </button>
          <button type="submit" form={form} className={primaryButtonClass} disabled={!ready}>
            {props.confirm ?? t('config.synoptics.draw.add')}
          </button>
        </>
      }
    >
      <form
        id={form}
        className="flex flex-col gap-3 text-sm"
        onSubmit={(event) => {
          event.preventDefault();
          if (ready) {
            props.onSubmit();
          }
        }}
      >
        {props.children}
        <p role="status">{props.disabled ? t('config.synoptics.draw.waits') : ''}</p>
      </form>
    </Dialog>
  );
}
