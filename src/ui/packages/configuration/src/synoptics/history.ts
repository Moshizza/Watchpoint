import type { PlanDocument } from './document.ts';

/** A pure change of a document. Gives the same document back when there is nothing to change. */
export type Command = (document: PlanDocument) => PlanDocument;

/** What a step did to one member of the document: whole, or for a list of the same length only the entries that differ. */
type Change =
  | { readonly before: unknown; readonly after: unknown }
  | { readonly entries: readonly (readonly [index: number, before: unknown, after: unknown])[] };

interface Step {
  /** Text of what was done (`config.synoptics.did.<label>`). */
  readonly label: string;
  readonly changes: ReadonlyMap<string, Change>;
  readonly selection: readonly [before: readonly string[], after: readonly string[]];
  /** Steps with the same key that follow each other quickly are one step (an arrow key held down). */
  readonly merge: string | undefined;
  readonly at: number;
}

/** The steps as a chain, so that adding one copies nothing, however many there are. */
interface Chain {
  readonly step: Step;
  readonly rest: Chain | undefined;
}

/** The plan in the editor: the document, what is selected and how it came to this. */
export interface PlanModel {
  readonly document: PlanDocument;
  readonly selection: readonly string[];
  readonly past: Chain | undefined;
  readonly future: Chain | undefined;
}

const mergeMs = 1_000;

function changesBetween(before: PlanDocument, after: PlanDocument): Map<string, Change> {
  const changes = new Map<string, Change>();
  for (const key of new Set([...Object.keys(before), ...Object.keys(after)])) {
    const [a, b] = [before[key], after[key]];
    if (a === b) {
      continue;
    }
    if (Array.isArray(a) && Array.isArray(b) && a.length === b.length) {
      const entries = a.flatMap((value: unknown, i) => (value === b[i] ? [] : [[i, value, b[i] as unknown] as const]));
      changes.set(key, { entries });
    } else {
      changes.set(key, { before: a, after: b });
    }
  }
  return changes;
}

function apply(document: PlanDocument, step: Step, back: boolean): PlanDocument {
  const next = new Map<string, unknown>(Object.entries(document));
  for (const [key, change] of step.changes) {
    if ('entries' in change) {
      const list = [...(next.get(key) as unknown[])];
      change.entries.forEach(([i, before, after]) => {
        list[i] = back ? before : after;
      });
      next.set(key, list);
      continue;
    }
    const value = back ? change.before : change.after;
    if (value === undefined) {
      // A member that was not there is not there again.
      next.delete(key);
    } else {
      next.set(key, value);
    }
  }
  return Object.fromEntries(next) as unknown as PlanDocument;
}

export const startModel = (document: PlanDocument): PlanModel => ({
  document,
  selection: [],
  past: undefined,
  future: undefined,
});

/** Does a command. What was undone before cannot be done again after it. */
export function run(
  model: PlanModel,
  label: string,
  command: Command,
  options: { readonly merge?: string; readonly at?: number; readonly select?: readonly string[] } = {},
): PlanModel {
  const document = command(model.document);
  if (document === model.document) {
    return model;
  }
  const at = options.at ?? Date.now();
  const ids = new Set(document.elements.map((e) => e.id));
  const selection = (options.select ?? model.selection).filter((id) => ids.has(id));
  const last = model.past?.step;
  const joined = options.merge !== undefined && last?.merge === options.merge && at - last.at < mergeMs;
  const from = joined ? apply(model.document, last, true) : model.document;
  const step: Step = {
    label,
    changes: changesBetween(from, document),
    selection: [joined ? last.selection[0] : model.selection, selection],
    merge: options.merge,
    at,
  };
  return { document, selection, past: { step, rest: joined ? model.past?.rest : model.past }, future: undefined };
}

export function undo(model: PlanModel): PlanModel {
  if (model.past === undefined) {
    return model;
  }
  const { step, rest } = model.past;
  return {
    document: apply(model.document, step, true),
    selection: step.selection[0],
    past: rest,
    future: { step, rest: model.future },
  };
}

export function redo(model: PlanModel): PlanModel {
  if (model.future === undefined) {
    return model;
  }
  const { step, rest } = model.future;
  return {
    document: apply(model.document, step, false),
    selection: step.selection[1],
    // Not joined with what is typed next.
    past: { step: { ...step, merge: undefined }, rest: model.past },
    future: rest,
  };
}

export const select = (model: PlanModel, ids: readonly string[]): PlanModel =>
  ids.length === model.selection.length && ids.every((id, i) => id === model.selection[i])
    ? model
    : { ...model, selection: ids };
