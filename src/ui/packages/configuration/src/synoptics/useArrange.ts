import { useOperation } from '@watchpoint/operation';
import { useMemo, useState } from 'react';
import { align, distribute, group, partsOf, reorder, setLocked, ungroup, type Order, type Side } from './arrange.ts';
import { clipboardOf, copyOf, freeLayer, pasteOf, type Copied } from './clipboard.ts';
import { remove } from './commands.ts';
import { changeable, type PlanDocument } from './document.ts';
import { boxesOf } from './picking.ts';
import type { Session } from './session.ts';

export const sides = ['left', 'centre', 'right', 'top', 'middle', 'bottom'] as const satisfies readonly Side[];
export const orders = ['front', 'forward', 'backward', 'back'] as const satisfies readonly Order[];

export type ArrangeAction =
  Side | Order | 'across' | 'down' | 'group' | 'ungroup' | 'lock' | 'unlock' | 'duplicate' | 'copy' | 'cut' | 'paste';

export interface Arrange {
  /** Whether the action does something with what is selected now. */
  can(action: ArrangeAction): boolean;
  run(action: ArrangeAction): void;
}

/** What is done with the selected elements as a whole (spec SYN §9.1): one place for the buttons and the keys. */
export function useArrange(
  session: Session,
  document: PlanDocument,
  selection: readonly string[],
  readOnly: boolean,
): Arrange {
  const { api, auth } = useOperation();
  const user = auth.session?.user?.id ?? 'anonymous';
  // What is copied is no part of the plan: the buttons are drawn again for it.
  const [, setCopies] = useState(0);
  return useMemo(() => {
    const clipboard = clipboardOf(api, user);
    const free = changeable(document, selection);
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    const chosen = selection.flatMap((id) => byId.get(id) ?? []);
    const paste = (copied: Copied, beside: number, label: string) => {
      const { command, ids } = pasteOf(copied, document, { newId: () => crypto.randomUUID(), beside });
      session.act(label, command, { select: ids });
    };
    const copied = () => copyOf(document, selection, boxesOf(document));
    const put = () => {
      clipboard.put(copied());
      setCopies((count) => count + 1);
    };

    const can = (action: ArrangeAction): boolean => {
      if (action === 'copy') {
        return chosen.length > 0;
      }
      if (readOnly) {
        return false;
      }
      switch (action) {
        case 'paste':
          return clipboard.has() && freeLayer(document) !== undefined;
        case 'duplicate':
          return chosen.length > 0 && freeLayer(document) !== undefined;
        case 'cut':
          return free.size > 0;
        case 'group':
          return free.size > 1;
        case 'ungroup':
          return chosen.some((e) => e.type === 'group' && free.has(e.id));
        case 'lock':
          return free.size > 0;
        case 'unlock':
          return chosen.some((e) => e.locked === true);
        case 'across':
        case 'down':
          return free.size > 0 && chosen.length > 2;
        case 'front':
        case 'forward':
        case 'backward':
        case 'back':
          return free.size > 0;
        default:
          return free.size > 0 && chosen.length > 1;
      }
    };
    const run = (action: ArrangeAction) => {
      if (!can(action)) {
        return;
      }
      switch (action) {
        case 'copy':
          put();
          break;
        case 'cut':
          put();
          session.act('cut', remove(selection));
          break;
        case 'paste': {
          const from = clipboard.take(document);
          if (from !== undefined) {
            paste(from.copied, from.beside, 'paste');
          }
          break;
        }
        case 'duplicate':
          paste(copied(), 1, 'duplicate');
          break;
        case 'group': {
          const id = crypto.randomUUID();
          session.act('group', group(selection, id, boxesOf(document)), { select: [id] });
          break;
        }
        case 'ungroup':
          session.act('ungroup', ungroup(selection), { select: partsOf(document, selection) });
          break;
        case 'lock':
        case 'unlock':
          session.act(action, setLocked(selection, action === 'lock'));
          break;
        case 'across':
        case 'down':
          session.act('distribute', distribute(selection, action, boxesOf(document)));
          break;
        case 'front':
        case 'forward':
        case 'backward':
        case 'back':
          session.act('order', reorder(selection, action));
          break;
        default:
          session.act('align', align(selection, action, boxesOf(document)));
      }
    };
    return { can, run };
  }, [api, user, session, document, selection, readOnly]);
}

/** The key of an action with Ctrl (or Cmd): letters as typed, whatever the language of the page. */
export function arrangeKey(key: string, shift: boolean): ArrangeAction | undefined {
  const keys: Readonly<Record<string, ArrangeAction>> = shift
    ? { g: 'ungroup', l: 'unlock', ']': 'front', '}': 'front', '[': 'back', '{': 'back' }
    : { g: 'group', l: 'lock', d: 'duplicate', c: 'copy', x: 'cut', v: 'paste', ']': 'forward', '[': 'backward' };
  return keys[key];
}
