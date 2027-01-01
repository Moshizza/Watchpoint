import { useEffect } from 'react';

/** Where Enter writes a line: there a held key goes on writing. */
const writing = 'textarea, [contenteditable], [role=textbox]:not(input)';

/**
 * Enter that is held down presses once. A browser presses a button again for each repetition, and sends a form again: what was meant as one
 * decision would answer the next question too, which has the focus by then (UIO §7).
 */
export function HeldEnter() {
  useEffect(() => {
    const once = (event: KeyboardEvent) => {
      if (
        event.key === 'Enter' &&
        event.repeat &&
        !(event.target instanceof Element && event.target.matches(writing))
      ) {
        event.preventDefault();
        event.stopPropagation();
      }
    };
    document.addEventListener('keydown', once, true);
    return () => document.removeEventListener('keydown', once, true);
  }, []);
  return null;
}
