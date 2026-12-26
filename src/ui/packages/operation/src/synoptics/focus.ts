/** Which plan shows a device best, and the places above one (spec SYN §8). */

export interface Placed {
  readonly id: string;
  readonly parentId: string | null;
}

/** The place and those above it, from the top; empty for one the caller does not see. */
export function chainOf<T extends Placed>(places: readonly T[], id: string | undefined): T[] {
  const byId = new Map(places.map((p) => [p.id, p]));
  const chain: T[] = [];
  for (let at = byId.get(id ?? ''); at !== undefined && !chain.includes(at); at = byId.get(at.parentId ?? '')) {
    chain.unshift(at);
  }
  return chain;
}

/** The plan of the deepest place that holds the device; else the first that shows it. */
export function bestPlan(
  plans: readonly { readonly id: string; readonly location?: string | null }[],
  chain: readonly { readonly id: string }[],
): string | undefined {
  const depth = (location: string | null | undefined) => chain.findIndex((p) => p.id === location);
  return [...plans].sort((a, b) => depth(b.location) - depth(a.location))[0]?.id;
}

/** A plan is not taken away from somebody who touched it in this time (milliseconds). */
export const restMs = 10_000;

/** Whether somebody is working: something open that asks for input, or a key or the pointer used just now. */
export function isWorking(root: ParentNode, lastInput: number, now: number): boolean {
  return (
    now - lastInput < restMs ||
    root.querySelector('[role="dialog"], [role="alertdialog"], [role="menu"], [data-testid="command-parameters"]') !==
      null
  );
}
