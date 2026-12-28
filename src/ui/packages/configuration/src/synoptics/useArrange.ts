import { useOperation } from '@watchpoint/operation';
import { useMemo, useState } from 'react';
import {
  align,
  distribute,
  group,
  lostWith,
  partsOf,
  reorder,
  setLocked,
  ungroup,
  type Order,
  type Side,
} from './arrange.ts';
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
  /** The last change took a group apart that had something of its own, which is gone. */
  readonly lost: boolean;
}

/** What is done with the selected elements as a whole (spec SYN §9.1): one place for the buttons and the keys. */
export function useArrange(
  session: Session,
  document: PlanDocument,
  selection: readonly string[],
  readOnly: boolean,
  /** The plan with the smart symbols of the site, for how large its elements are. */
  shown: PlanDocument = document,
): Arrange {
  const { api, auth } = useOperation();
  const user = auth.session?.user?.id ?? 'anonymous';
  // What is copied is no part of the plan: the buttons are drawn again for it.
  const [, setCopies] = useState(0);
  const [lossy, setLossy] = useState<PlanDocument>();
  return useMemo(() => {
    const clipboard = clipboardOf(api, user);
    const free = changeable(document, selection);
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    const chosen = selection.flatMap((id) => byId.get(id) ?? []);
    const paste = (copied: Copied, beside: number, label: string) => {
      const { command, ids } = pasteOf(copied, document, { newId: () => crypto.randomUUID(), beside });
      session.act(label, command, { select: ids });
    };
    const copied = (ids: Iterable<string> = selection) => copyOf(document, [...ids], boxesOf(shown));
    const put = (what: Copied) => {
      clipboard.put(what);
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
          put(copied());
          break;
        case 'cut':
          // Only what is taken out: what is locked stays, and is not doubled by pasting.
          put(copied(free));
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
          session.act('group', group(selection, id, boxesOf(shown)), { select: [id] });
          break;
        }
        case 'ungroup':
          session.act('ungroup', ungroup(selection), { select: partsOf(document, selection) });
          setLossy(lostWith(document, selection) ? session.state().model?.document : undefined);
          break;
        case 'lock':
        case 'unlock':
          session.act(action, setLocked(selection, action === 'lock'));
          break;
        case 'across':
        case 'down':
          session.act('distribute', distribute(selection, action, boxesOf(shown)));
          break;
        case 'front':
        case 'forward':
        case 'backward':
        case 'back':
          session.act('order', reorder(selection, action));
          break;
        default:
          session.act('align', align(selection, action, boxesOf(shown)));
      }
    };
    return { can, run, lost: lossy === document };
  }, [api, user, session, document, selection, readOnly, lossy, shown]);
}
