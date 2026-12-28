import { openDocument, type PlanDocument } from './document.ts';
import { redo, run, select, startModel, undo, type Command, type PlanModel } from './history.ts';
import type { PlanRead, Target } from './planStore.ts';
import { createSaver, type SaveStatus, type Saver, type Stored } from './saver.ts';

/** What the page shows of the plan in the editor. */
export interface SessionState {
  /** `undefined` until the plan was read. */
  readonly model: PlanModel | undefined;
  readonly status: SaveStatus;
  /** What was read cannot be opened. */
  readonly unreadable: boolean;
}

type Write = (
  target: Target,
  document: PlanDocument,
  known: readonly unknown[],
) => Promise<{ readonly stored: Stored; readonly target: Target }>;

/** One plan in the editor, from opening to closing: its model and its saving, without the page. */
export function createSession(write: Write) {
  let state: SessionState = { model: undefined, status: { kind: 'saved' }, unreadable: false };
  let target: Target | undefined;
  let saver: Saver | undefined;
  let paused = true;
  const listeners = new Set<() => void>();

  const set = (next: Partial<SessionState>) => {
    state = { ...state, ...next };
    listeners.forEach((listener) => {
      listener();
    });
  };
  const change = (next: (model: PlanModel) => PlanModel) => {
    const before = state.model;
    const model = before === undefined ? undefined : next(before);
    if (model !== before) {
      set({ model });
      if (model?.document !== before?.document) {
        saver?.changed();
      }
    }
  };
  const current = () => {
    if (state.model === undefined) {
      throw new Error('no plan is open');
    }
    return state.model.document;
  };

  /** Shows a document as the one the server holds. */
  const start = (document: PlanDocument) => {
    set({ model: startModel(document), unreadable: false });
    if (saver === undefined) {
      saver = createSaver(
        {
          current,
          store: async (sent, known) => {
            if (target === undefined) {
              throw new Error('no draft');
            }
            const result = await write(target, sent, known);
            target = result.target;
            return result.stored;
          },
          onStatus: (status) => {
            set({ status });
          },
        },
        document,
      );
      saver.pause(paused);
    } else {
      saver.reset(document);
    }
  };

  return {
    state: () => state,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    /** The plan was read, for the first time or again. Unsaved work stays, whatever was read. */
    read(plan: PlanRead) {
      const unsaved = saver !== undefined && saver.status().kind !== 'saved';
      if (unsaved && plan.target === undefined) {
        // Without a draft the server gives what the reader may see, which says nothing about the work here.
        return;
      }
      const document = openDocument(plan.content);
      if (document === undefined) {
        if (!unsaved) {
          set({ model: undefined, unreadable: true });
        }
        return;
      }
      const found = saver === undefined || state.model === undefined ? 'newer' : saver.read(document);
      if (found !== 'conflict') {
        target = plan.target;
      }
      if (found === 'newer') {
        start(document);
      }
    },
    /** Does a command, unless the plan can only be looked at. */
    act(label: string, command: Command, options?: Parameters<typeof run>[3]) {
      if (!paused) {
        change((model) => run(model, label, command, options));
      }
    },
    undo: () => {
      if (!paused) {
        change(undo);
      }
    },
    redo: () => {
      if (!paused) {
        change(redo);
      }
    },
    select: (ids: readonly string[]) => {
      change((model) => select(model, ids));
    },
    /** While paused the plan can only be looked at, and nothing is written. */
    pause(on: boolean) {
      paused = on;
      saver?.pause(on);
    },
    save: () => saver?.save() ?? Promise.resolve(true),
    /** After a conflict: the work here is given up for what the server holds. */
    takeTheirs() {
      if (state.status.kind === 'conflict') {
        const document = openDocument(state.status.theirs);
        if (document === undefined) {
          set({ model: undefined, unreadable: true });
          saver?.reset(state.status.theirs);
        } else {
          start(document);
        }
      }
    },
    /** The document the server is known to hold: the paths of its problems lead into it. */
    saved: () => saver?.saved() as PlanDocument | undefined,
    close() {
      saver?.close();
    },
  };
}

export type Session = ReturnType<typeof createSession>;
