import { Minus, Pencil, Plus, type LucideIcon } from 'lucide-react';

export type ChangeKind = 'added' | 'removed' | 'changed';

const signs: Record<ChangeKind, LucideIcon> = { added: Plus, removed: Minus, changed: Pencil };

/** What happened to one thing of a comparison: its sign and the word. No colour: those of the states belong to states. */
export function ChangeSign(props: { kind: ChangeKind; word: string }) {
  const Icon = signs[props.kind];
  return (
    <span className="inline-flex shrink-0 items-center gap-1 font-semibold" data-change={props.kind}>
      <Icon aria-hidden="true" className="size-4 shrink-0" />
      {props.word}
    </span>
  );
}
