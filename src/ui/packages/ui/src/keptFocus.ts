import { type RefObject, useLayoutEffect, useRef, useState } from 'react';

/**
 * Keeps the focus in a field when what has it goes away with a choice: the entry that was chosen, the button that took somebody away. The browser
 * would drop it to the page. Call `keep` together with the change; once it is on the page the focus is on the `next`th button of the chosen ones
 * (`[data-chosen] button`), or without one in the field itself. `returning` is true while the focus is put back: a field whose list opens with the
 * focus leaves it closed then.
 */
export function useKeptFocus<T extends HTMLElement>(): {
  group: RefObject<T | null>;
  returning: RefObject<boolean>;
  keep: (next?: number) => void;
} {
  const group = useRef<T>(null);
  const returning = useRef(false);
  const [kept, setKept] = useState<{ next: number | undefined }>();
  useLayoutEffect(() => {
    const has = document.activeElement;
    if (
      kept === undefined ||
      group.current === null ||
      (group.current.contains(has) && has?.matches(':disabled') === false)
    ) {
      return;
    }
    const chosen = [...group.current.querySelectorAll<HTMLElement>('[data-chosen] button:not(:disabled)')];
    const field = group.current.querySelector<HTMLElement>('input:not(:disabled), select:not(:disabled)');
    returning.current = true;
    (kept.next === undefined ? (field ?? chosen.at(-1)) : (chosen[kept.next] ?? chosen.at(-1) ?? field))?.focus();
    returning.current = false;
  }, [kept]);
  return {
    group,
    returning,
    keep: (next) => {
      setKept({ next });
    },
  };
}
