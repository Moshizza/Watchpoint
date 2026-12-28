import { sameContent, type PlanDocument } from './document.ts';

/** What became of one try to store a document. */
export type Stored =
  | { readonly kind: 'stored' }
  /** Somebody else changed the plan since it was read: nothing was written. */
  | { readonly kind: 'conflict'; readonly theirs: unknown };

export type SaveStatus =
  | { readonly kind: 'saved' }
  | { readonly kind: 'unsaved' }
  | { readonly kind: 'saving' }
  /** Not stored; it is tried again. */
  | { readonly kind: 'failed'; readonly error: unknown }
  | { readonly kind: 'conflict'; readonly theirs: unknown };

export interface SaverOptions {
  /** The document in the editor now. */
  current(): PlanDocument;
  /**
   * Writes a document; throws when that fails. `known` is what the server may hold through this editor: what it was read
   * or written with, and what was sent without an answer. Anything else on the server is somebody else's work.
   */
  store(document: PlanDocument, known: readonly unknown[]): Promise<Stored>;
  onStatus(status: SaveStatus): void;
}

/** How long after the first unsaved change it is saved (spec SYN §9.1). */
export const saveAfterMs = 10_000;
/** How long after a failure it is tried again; the last one goes on. */
export const retryAfterMs = [5_000, 15_000, 30_000] as const;

/**
 * Keeps the server's copy of the plan up to date (spec SYN §9.1): one write at a time, some seconds after a change. It never
 * writes over what somebody else wrote, and never calls something saved that is not.
 */
export function createSaver(options: SaverOptions, held: unknown) {
  /** What the server holds, as far as is known. */
  let saved = held;
  /** Documents that were sent without an answer: the server may hold one of them. */
  let unanswered: PlanDocument[] = [];
  let status: SaveStatus = { kind: 'saved' };
  let failures = 0;
  let paused = false;
  let closed = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let busy: Promise<boolean> | undefined;
  const isSaved = () => unanswered.length === 0 && sameContent(options.current(), saved);

  const say = (next: SaveStatus) => {
    if (next.kind !== status.kind || next.kind === 'failed') {
      status = next;
      if (!closed) {
        options.onStatus(next);
      }
    }
  };
  const stop = () => {
    clearTimeout(timer);
    timer = undefined;
  };
  const wait = (ms: number) => {
    if (timer === undefined && !paused && !closed) {
      timer = setTimeout(() => {
        timer = undefined;
        void once();
      }, ms);
    }
  };

  const write = async (): Promise<boolean> => {
    if (isSaved()) {
      say({ kind: 'saved' });
      return true;
    }
    if (paused || status.kind === 'conflict') {
      return false;
    }
    const document = options.current();
    say({ kind: 'saving' });
    try {
      const result = await options.store(document, [saved, ...unanswered]);
      if (result.kind === 'conflict') {
        say(result);
        return false;
      }
    } catch (error) {
      unanswered.push(document);
      const delay = retryAfterMs[Math.min(failures, retryAfterMs.length - 1)] ?? saveAfterMs;
      failures += 1;
      say({ kind: 'failed', error });
      wait(delay);
      return false;
    }
    failures = 0;
    saved = document;
    unanswered = [];
    if (isSaved()) {
      say({ kind: 'saved' });
    } else {
      // Changed while it was written.
      say({ kind: 'unsaved' });
      wait(saveAfterMs);
    }
    return true;
  };

  /** One write, or the one that is on its way. */
  const once = (): Promise<boolean> => {
    stop();
    busy ??= write().finally(() => {
      busy = undefined;
    });
    return busy;
  };

  /** Saves now, also what is changed meanwhile; true when the server holds everything. */
  const save = async (): Promise<boolean> => {
    while (await once()) {
      if (isSaved()) {
        return true;
      }
    }
    return false;
  };

  return {
    /** The document in the editor is another one. */
    changed() {
      if (status.kind === 'saved' || status.kind === 'unsaved') {
        if (isSaved()) {
          stop();
          say({ kind: 'saved' });
          return;
        }
        say({ kind: 'unsaved' });
        wait(saveAfterMs);
      }
    },
    save,
    /** While paused nothing is written (no draft, somebody else's lock); what is unsaved stays unsaved. */
    pause(on: boolean) {
      paused = on;
      if (on) {
        stop();
      } else if (status.kind === 'unsaved' || status.kind === 'failed') {
        wait(0);
      }
    },
    /**
     * The server's copy was read again. `newer`: it is another one and nothing is unsaved, so the editor may show it.
     * `conflict`: it is another one than the unsaved work stands on.
     */
    read(content: unknown): 'same' | 'newer' | 'conflict' {
      // A write on its way finds out by itself.
      if (busy !== undefined || [saved, ...unanswered].some((known) => sameContent(content, known))) {
        return 'same';
      }
      if (status.kind === 'saved') {
        return 'newer';
      }
      stop();
      say({ kind: 'conflict', theirs: content });
      return 'conflict';
    },
    /** The editor starts over from what the server holds. */
    reset(content: unknown) {
      stop();
      saved = content;
      unanswered = [];
      failures = 0;
      say({ kind: 'saved' });
    },
    /** What the server is known to hold. */
    saved: () => saved,
    status: () => status,
    /** No more words to the page; what is unsaved is sent once more. */
    close() {
      closed = true;
      stop();
      // Also behind a write on its way: what was changed since then is not in it.
      if (status.kind === 'unsaved' || status.kind === 'failed' || status.kind === 'saving') {
        void save();
      }
    },
  };
}

export type Saver = ReturnType<typeof createSaver>;
