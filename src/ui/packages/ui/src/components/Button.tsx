import { cva, type VariantProps } from 'class-variance-authority';
import { LoaderCircle } from 'lucide-react';
import type { ComponentProps, ReactNode } from 'react';
import { cn, focusRing, navItem } from '../utils.ts';
import { Tooltip } from './Tooltip.tsx';

/** The look of a button, for a link that must look like one; everything else takes `Button`. */
export const buttonStyle = cva(
  [
    'inline-flex shrink-0 cursor-pointer items-center justify-center gap-2 rounded-button border text-sm font-semibold select-none',
    'disabled:cursor-not-allowed disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50 [&_svg]:size-4 [&_svg]:shrink-0',
    // A button that stays pressed (`aria-pressed`) shows it by its line and its ground.
    'aria-pressed:border-wp-accent aria-pressed:bg-wp-selected',
    focusRing,
  ],
  {
    variants: {
      variant: {
        secondary: 'border-wp-control bg-wp-surface-raised text-wp-text enabled:hover:bg-wp-selected',
        primary: 'border-transparent bg-wp-primary text-wp-primary-fg enabled:hover:brightness-95',
        quiet: 'border-transparent bg-transparent text-wp-accent enabled:hover:bg-wp-surface-raised',
      },
      size: { md: 'min-h-10.5 px-4', sm: 'min-h-8 px-3' },
      square: { true: 'px-0', false: '' },
    },
    compoundVariants: [
      { square: true, size: 'md', class: 'w-10.5' },
      { square: true, size: 'sm', class: 'w-8' },
    ],
    defaultVariants: { variant: 'secondary', size: 'md', square: false },
  },
);

export interface ButtonProps extends ComponentProps<'button'>, Omit<VariantProps<typeof buttonStyle>, 'square'> {
  /** A sign before the text. */
  icon?: ReactNode;
  /** Something runs: the button shows it and does nothing, but keeps the focus. */
  busy?: boolean;
}

/** One `primary` button at most in a view: what the user most likely came for. `quiet` for what is seldom needed. */
export function Button({ variant, size, icon, busy = false, className, children, onClick, ...rest }: ButtonProps) {
  return (
    <button
      type="button"
      aria-busy={busy || undefined}
      aria-disabled={busy || undefined}
      className={cn(buttonStyle({ variant, size }), className)}
      {...rest}
      onClick={
        busy
          ? (event) => {
              // Nor does it send its form, also not by Enter in a field.
              event.preventDefault();
              event.stopPropagation();
            }
          : onClick
      }
    >
      {busy ? <LoaderCircle className="animate-spin motion-reduce:animate-none" aria-hidden="true" /> : icon}
      {children}
    </button>
  );
}

export interface IconButtonProps extends Omit<ButtonProps, 'icon' | 'busy' | 'children'> {
  /** What it does: read out, and shown as a tooltip. */
  label: string;
  /** The words of the tooltip, where they say more than the label: its keys. */
  tip?: string;
  children: ReactNode;
}

/** A button with a sign only. */
export function IconButton({ label, tip = label, variant, size, className, children, ...rest }: IconButtonProps) {
  return (
    <Tooltip text={tip}>
      <button
        type="button"
        aria-label={label}
        // The tooltip says the same once more.
        aria-describedby={undefined}
        className={cn(buttonStyle({ variant, size, square: true }), className)}
        {...rest}
      >
        {children}
      </button>
    </Tooltip>
  );
}

export interface NavButtonProps extends ComponentProps<'button'> {
  /** One is there now. */
  current?: boolean;
}

/** An entry of a list one goes somewhere with. Where it is a link, the link takes `navItem()`. */
export function NavButton({ current = false, className, ...rest }: NavButtonProps) {
  return (
    <button
      type="button"
      aria-current={current ? 'page' : undefined}
      className={cn(navItem(current), className)}
      {...rest}
    />
  );
}

/** A button inside something that has its own look (the arrow of a tree row): it brings no colour, line or height of its own. */
export function BareButton({ className, ...rest }: ComponentProps<'button'>) {
  return (
    <button
      type="button"
      className={cn('cursor-pointer disabled:cursor-not-allowed', focusRing, className)}
      {...rest}
    />
  );
}
