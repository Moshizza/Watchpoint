import * as RadixDialog from '@radix-ui/react-dialog';
import * as RadixMenu from '@radix-ui/react-dropdown-menu';
import * as RadixPopover from '@radix-ui/react-popover';
import { useCulture, useT } from '@watchpoint/i18n';
import { X } from 'lucide-react';
import { useRef, type ComponentProps, type ReactElement, type ReactNode } from 'react';
import { cn } from '../utils.ts';
import { IconButton } from './Button.tsx';
import { FieldContext } from './Field.tsx';

/** The area of a small popup. See-through where the skin has it; `solid` over live video and plans, where that would cost too much. */
const popup = (solid: boolean) =>
  cn(
    'z-50 rounded-lg border border-wp-control text-sm text-wp-text shadow-lg',
    solid ? 'bg-wp-surface' : 'bg-wp-menu [backdrop-filter:var(--wp-blur)]',
  );

/** What had the focus when a dialog opened, and the dialog or popover around it: that can still be there when the button is gone. */
export interface Origin {
  readonly element: Element | null;
  readonly around: Element | null;
}

export const originOf = (element: Element | null | undefined): Origin => ({
  // The page itself has the focus when nothing has it.
  element: element === document.body ? null : (element ?? null),
  around: element?.closest('[role="dialog"]') ?? null,
});

/** Where the focus goes when a dialog closes: to the button that opened it, else to the dialog around that, else to the title of the page. */
export function giveBackFocus(event: Event, { element, around }: Origin) {
  event.preventDefault();
  for (const target of [element, around, document.querySelector('[data-page-title]')]) {
    if (target instanceof HTMLElement && target.isConnected && !target.matches(':disabled')) {
      target.focus();
      if (document.activeElement === target) {
        return;
      }
    }
  }
}

export interface DialogProps {
  title: ReactNode;
  onClose: () => void;
  children?: ReactNode;
  /** The buttons, the main one last. */
  footer?: ReactNode;
  wide?: boolean;
  testId?: string;
  /** What has the focus after it is closed, where that is not what had it before. */
  returnFocusTo?: () => HTMLElement | null | undefined;
}

/**
 * A question or a form that must be answered first; it is open as long as it is drawn. Escape and the cross close it, a click beside it does
 * not: what was typed would be lost. Where Escape means something else (the suggestions of a code editor), `data-own-escape` keeps it there.
 */
export function Dialog({ title, onClose, children, footer, wide = false, testId, returnFocusTo }: DialogProps) {
  const t = useT('app');
  const { dir } = useCulture();
  const origin = useRef<Origin>(originOf(null));
  return (
    <RadixDialog.Root open onOpenChange={(open) => !open && onClose()}>
      <RadixDialog.Portal>
        <RadixDialog.Overlay className="fixed inset-0 z-50 bg-black/60" />
        <RadixDialog.Content
          dir={dir}
          data-testid={testId}
          aria-describedby={undefined}
          onOpenAutoFocus={(event) => {
            origin.current = originOf(document.activeElement);
            const panel = event.currentTarget as HTMLElement;
            const first = panel.querySelector<HTMLElement>(
              ':is(input, textarea, select, button:not([data-close])):not(:disabled)',
            );
            // With the cross alone the panel has it: on the cross it would open its words.
            event.preventDefault();
            (first ?? panel).focus();
          }}
          onEscapeKeyDown={(event) => {
            if ((event.target as Element | null)?.closest?.('[data-own-escape]') != null) {
              event.preventDefault();
            }
          }}
          onCloseAutoFocus={(event) => {
            const wanted = returnFocusTo?.();
            giveBackFocus(event, wanted == null ? origin.current : originOf(wanted));
          }}
          onInteractOutside={(event) => event.preventDefault()}
          className={cn(
            'fixed inset-0 z-50 m-auto flex h-fit max-h-[90dvh] w-[calc(100%-2rem)] flex-col gap-4 overflow-auto p-5 outline-none',
            'rounded-lg border border-wp-control bg-wp-surface text-sm text-wp-text shadow-lg',
            wide ? 'max-w-4xl' : 'max-w-lg',
          )}
        >
          <header className="flex items-start justify-between gap-3">
            <RadixDialog.Title className="text-lg font-semibold">{title}</RadixDialog.Title>
            <IconButton data-close label={t('dialog.close')} variant="quiet" size="sm" onClick={onClose}>
              <X aria-hidden="true" />
            </IconButton>
          </header>
          <FieldContext value={undefined}>{children}</FieldContext>
          {footer !== undefined && <footer className="flex flex-wrap justify-end gap-2">{footer}</footer>}
        </RadixDialog.Content>
      </RadixDialog.Portal>
    </RadixDialog.Root>
  );
}

interface PopupProps {
  /** The button that opens it. */
  trigger: ReactElement;
  children: ReactNode;
  align?: 'start' | 'center' | 'end';
  solid?: boolean;
  open?: boolean;
  onOpenChange?: (open: boolean) => void;
  className?: string;
}

/** A small area at a button, with anything in it: filters, details. */
export function Popover({
  trigger,
  label,
  children,
  align = 'start',
  solid = false,
  className,
  ...root
}: PopupProps & { label: string }) {
  const { dir } = useCulture();
  return (
    <RadixPopover.Root {...root}>
      <RadixPopover.Trigger asChild>{trigger}</RadixPopover.Trigger>
      <RadixPopover.Portal>
        <RadixPopover.Content
          dir={dir}
          aria-label={label}
          align={align}
          sideOffset={6}
          collisionPadding={8}
          className={cn(popup(solid), 'max-w-[calc(100vw-1rem)] p-4 outline-none', className)}
        >
          <FieldContext value={undefined}>{children}</FieldContext>
        </RadixPopover.Content>
      </RadixPopover.Portal>
    </RadixPopover.Root>
  );
}

/** Things to do, at a button: `MenuItem`s, with a `MenuSeparator` between groups. */
export function Menu({ trigger, children, align = 'end', solid = false, className, ...root }: PopupProps) {
  const { dir } = useCulture();
  return (
    // The page behind stays alive: an alarm that comes meanwhile is read out and can be reached.
    <RadixMenu.Root dir={dir} modal={false} {...root}>
      <RadixMenu.Trigger asChild>{trigger}</RadixMenu.Trigger>
      <RadixMenu.Portal>
        <RadixMenu.Content
          align={align}
          sideOffset={6}
          collisionPadding={8}
          className={cn(popup(solid), 'min-w-48 p-1.5 outline-none', className)}
        >
          {children}
        </RadixMenu.Content>
      </RadixMenu.Portal>
    </RadixMenu.Root>
  );
}

export function MenuItem({
  icon,
  className,
  children,
  ...rest
}: ComponentProps<typeof RadixMenu.Item> & { icon?: ReactNode }) {
  return (
    <RadixMenu.Item
      className={cn(
        'flex min-h-10 cursor-pointer items-center gap-2.5 rounded px-3 outline-none [&>svg]:size-4 [&>svg]:shrink-0',
        // The one the keyboard is on is marked by more than a slightly other ground.
        'data-[highlighted]:bg-wp-primary data-[highlighted]:text-wp-primary-fg data-[disabled]:cursor-not-allowed data-[disabled]:opacity-50',
        className,
      )}
      {...rest}
    >
      {icon}
      {children}
    </RadixMenu.Item>
  );
}

export function MenuSeparator() {
  return <RadixMenu.Separator className="mx-3 my-1.5 h-px bg-wp-border" />;
}
