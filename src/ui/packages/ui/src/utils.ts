import { type ClassValue, clsx } from 'clsx';

export function cn(...inputs: ClassValue[]): string {
  return clsx(inputs);
}

/** How every control shows that the keyboard is on it. */
export const focusRing = 'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-wp-accent';

/** An entry of a list one goes somewhere with, as a link or a button; the current one has `aria-current`. */
export const navItem = (current = false) =>
  cn(
    'flex min-h-9 w-full cursor-pointer items-center gap-2.5 rounded px-3 py-1.5 text-start text-sm [&>svg]:size-4 [&>svg]:shrink-0',
    current ? 'bg-wp-selected font-semibold' : 'hover:bg-wp-surface-raised',
    focusRing,
  );
