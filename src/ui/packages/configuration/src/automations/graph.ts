import {
  branchesOf,
  changeStep,
  edgesOf,
  ends,
  heldFlows,
  stepsOf,
  type FlowDocument,
  type FlowEdge,
  type StepNode,
} from './flow.ts';

/**
 * The changes of a drawing of the steps (AUT §9). A drawing can say what a list cannot: ways that cross, a step nothing leads
 * to yet. Each change touches only the steps and edges it is about; `undefined`: it cannot be done.
 */

export interface Point {
  x: number;
  y: number;
}
/** The end of a step where a way begins: its one end (no `branch`), or an outcome. */
export interface Outlet {
  from: string;
  branch?: string | undefined;
}

const branchOf = (edge: FlowEdge): string | undefined => edge.branch ?? undefined;
const isAt = (edge: FlowEdge, outlet: Outlet) => edge.from === outlet.from && branchOf(edge) === outlet.branch;
const withEdges = (flow: FlowDocument, edges: readonly FlowEdge[]): FlowDocument => ({ ...flow, edges });

/** Where a step can go on: its outcomes, and those that only an edge names. */
export function outletsOf(flow: FlowDocument, step: StepNode): Outlet[] {
  const edges = (edgesOf(flow) ?? []).filter((edge) => edge.from === step.id);
  const named = new Set<string | undefined>([
    ...(ends(step) ? [] : branchesOf(step, edges).length > 0 ? branchesOf(step, edges) : [undefined]),
    ...edges.map(branchOf),
  ]);
  return [...named].map((branch) => ({ from: step.id, branch }));
}

/** The step a way leads to. */
export const nextOf = (flow: FlowDocument, outlet: Outlet): string | undefined =>
  (edgesOf(flow) ?? []).find((edge) => isAt(edge, outlet))?.to;

/** The steps that can come after one, itself included. */
export function stepsAfter(flow: FlowDocument, id: string): Set<string> {
  const edges = edgesOf(flow) ?? [];
  const found = new Set([id]);
  const open = [id];
  for (let at = open.pop(); at !== undefined; at = open.pop()) {
    for (const edge of edges) {
      if (edge.from === at && !found.has(edge.to)) {
        found.add(edge.to);
        open.push(edge.to);
      }
    }
  }
  return found;
}

/** The steps nothing leads to, when there are several: a run has one beginning, and the service refuses the others. */
export function looseSteps(flow: FlowDocument): string[] {
  const led = new Set((edgesOf(flow) ?? []).map((edge) => edge.to));
  const loose = stepsOf(flow).flatMap((step) => (led.has(step.id) ? [] : [step.id]));
  return loose.length > 1 ? loose : [];
}

/** Lets a way lead to a step, or nowhere. A run never goes back (AUT §4), so a way back is refused. */
export function connect(flow: FlowDocument, outlet: Outlet, to: string | undefined): FlowDocument | undefined {
  const edges = edgesOf(flow);
  const steps = stepsOf(flow);
  const from = steps.find((step) => step.id === outlet.from);
  if (edges === undefined || from === undefined) {
    return undefined;
  }
  const at = edges.findIndex((edge) => isAt(edge, outlet));
  const before = edges[at];
  if (to === undefined) {
    return before === undefined ? flow : withEdges(flow, edges.toSpliced(at, 1));
  }
  if (before?.to === to) {
    return flow;
  }
  if (
    !steps.some((step) => step.id === to) ||
    !outletsOf(flow, from).some((known) => known.branch === outlet.branch) ||
    stepsAfter(flow, to).has(outlet.from)
  ) {
    return undefined;
  }
  return withEdges(
    flow,
    before === undefined
      ? [...edges, { from: outlet.from, ...(outlet.branch === undefined ? {} : { branch: outlet.branch }), to }]
      : edges.with(at, { ...before, to }),
  );
}

/** Adds a step: into a way, so that it goes on where the way went, or unconnected. */
export function addStep(flow: FlowDocument, step: StepNode, into?: Outlet): FlowDocument | undefined {
  const added: FlowDocument = { ...flow, nodes: [...((flow['nodes'] as unknown[] | undefined) ?? []), step] };
  if (into === undefined) {
    return added;
  }
  const following = nextOf(flow, into);
  let next = connect(added, into, step.id);
  if (following !== undefined) {
    for (const outlet of outletsOf(added, step)) {
      next = next === undefined ? undefined : connect(next, outlet, following);
    }
  }
  return next;
}

/** Takes one step out. What led to it goes on where it went, when that is one step only; its ways stay as they are. */
export function takeOut(flow: FlowDocument, id: string): FlowDocument {
  const edges = edgesOf(flow);
  const nodes = (flow['nodes'] as unknown[]).filter((node) => (node as { id?: unknown } | null)?.id !== id);
  if (edges === undefined) {
    return { ...flow, nodes };
  }
  const targets = [...new Set(edges.filter((edge) => edge.from === id).map((edge) => edge.to))];
  const following = targets.length === 1 ? targets[0] : undefined;
  return withEdges(
    { ...flow, nodes },
    edges
      .filter((edge) => edge.from !== id)
      .flatMap((edge) => (edge.to !== id ? [edge] : following === undefined ? [] : [{ ...edge, to: following }])),
  );
}

/** Where the document says that a step stands. */
export function positionOf(step: StepNode): Point | undefined {
  const position = step['position'] as { x?: unknown; y?: unknown } | null | undefined;
  const [x, y] = [position?.x, position?.y];
  return typeof x === 'number' && typeof y === 'number' && Number.isFinite(x) && Number.isFinite(y)
    ? { x, y }
    : undefined;
}

/** Writes where steps stand; the others are not touched. */
export function place(flow: FlowDocument, points: ReadonlyMap<string, Point>): FlowDocument {
  return stepsOf(flow).reduce((next, step) => {
    const point = points.get(step.id);
    const before = positionOf(step);
    const [x, y] = [Math.round(point?.x ?? 0), Math.round(point?.y ?? 0)];
    return point === undefined || (before?.x === x && before.y === y)
      ? next
      : changeStep(next, step.id, {
          ...step,
          position: { ...(before === undefined ? {} : (step['position'] as object)), x, y },
        });
  }, flow);
}

/** Forgets where the steps stand: they are laid out again, and so is what is added later. */
export function forgetPlaces(flow: FlowDocument): FlowDocument {
  return stepsOf(flow).reduce(
    (next, step) =>
      'position' in step
        ? changeStep(
            next,
            step.id,
            Object.fromEntries(Object.entries(step).filter(([member]) => member !== 'position')) as StepNode,
          )
        : next,
    flow,
  );
}

/** A way into the flows that steps hold: which step, and which of its flows. */
export interface Level {
  step: string;
  path: string;
}
export interface OpenFlow {
  flow: FlowDocument;
  pointer: string;
  /** The outermost flow with another one at this place. */
  put(flow: FlowDocument): FlowDocument;
  /** The levels that were found: a step may have been removed meanwhile. */
  levels: readonly Level[];
}

/** The flow at a place inside others. */
export function openFlow(flow: FlowDocument, pointer: string, levels: readonly Level[]): OpenFlow {
  return levels.reduce<OpenFlow & { lost?: boolean }>(
    (outer, level) => {
      const step =
        outer.lost === true ? undefined : stepsOf(outer.flow).find((candidate) => candidate.id === level.step);
      const held = step === undefined ? undefined : heldFlows(step).find((candidate) => candidate.path === level.path);
      if (step === undefined || held === undefined) {
        return { ...outer, lost: true };
      }
      return {
        flow: held.flow,
        pointer: `${outer.pointer}/nodes/${(outer.flow['nodes'] as unknown[]).indexOf(step)}/${level.path}`,
        put: (next) => outer.put(changeStep(outer.flow, step.id, held.put(next))),
        levels: [...outer.levels, level],
      };
    },
    { flow, pointer, put: (next) => next, levels: [] },
  );
}
