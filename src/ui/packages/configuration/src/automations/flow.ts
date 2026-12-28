/**
 * The steps of an automation as a list (AUT §4, §9). The document says what follows what with edges; people read steps one
 * below the other, the ways of a decision indented. Both say the same, and the document is what counts: a change touches the
 * steps and edges it is about and leaves everything else word for word, also what this version does not know.
 */

/** A step as the document has it, with members this version may not know. */
export type StepNode = { id: string; type: string } & Record<string, unknown>;
export interface FlowEdge {
  from: string;
  to: string;
  branch?: string;
  [member: string]: unknown;
}
/** The document itself, or the `body` of a step that holds others. */
export type FlowDocument = Record<string, unknown>;

/**
 * Where a way goes after its last step: on with what stands below the decision, nowhere (the run ends), or on at a step that
 * stands somewhere else.
 */
export type Exit = 'next' | 'stop' | { at: string };
export interface Block {
  steps: ListedStep[];
  exit: Exit;
}
export interface ListedStep {
  id: string;
  ways: { branch: string; block: Block }[];
}
/** A list of the flow: the outermost (no `step`), or a way of a decision. */
export interface Place {
  step?: string;
  branch?: string;
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const listOf = (flow: FlowDocument, member: string): unknown[] | undefined => {
  const value = flow[member];
  return value === undefined || value === null ? [] : Array.isArray(value) ? value : undefined;
};

/** The steps that can be shown: those with an id and a type. */
export const stepsOf = (flow: FlowDocument): StepNode[] =>
  (listOf(flow, 'nodes') ?? []).filter(
    (node): node is StepNode => isRecord(node) && typeof node['id'] === 'string' && typeof node['type'] === 'string',
  );

const edgesOf = (flow: FlowDocument): FlowEdge[] | undefined => {
  const edges = listOf(flow, 'edges');
  return edges?.every(
    (edge): edge is FlowEdge =>
      isRecord(edge) &&
      typeof edge['from'] === 'string' &&
      typeof edge['to'] === 'string' &&
      (edge['branch'] === undefined || edge['branch'] === null || typeof edge['branch'] === 'string'),
  ) === true
    ? (edges as FlowEdge[])
    : undefined;
};

/** The outcomes a step can go on with (AUT §4.1); empty: it goes on in one way. */
export function branchesOf(step: StepNode, edges: readonly FlowEdge[] = []): string[] {
  switch (step.type) {
    case 'if':
      return ['then', 'else'];
    case 'waitUntil':
      return ['met', 'timeout'];
    case 'try':
      return ['done', 'failed'];
    case 'switch': {
      const cases = Array.isArray(step['cases']) ? (step['cases'] as unknown[]) : [];
      return [
        ...cases
          .map((c) => (isRecord(c) ? c['branch'] : undefined))
          .filter((branch): branch is string => typeof branch === 'string' && branch !== ''),
        'default',
      ];
    }
    default:
      // A step this version does not know tells its outcomes with its edges.
      return knownTypes.has(step.type)
        ? []
        : [...new Set(edges.filter((edge) => edge.from === step.id).flatMap((edge) => edge.branch ?? []))];
  }
}

/** The steps the service runs (AUT §4.1 "What runs today"). */
export const knownTypes: ReadonlySet<string> = new Set([
  'command',
  'raiseAlarm',
  'updateAlarm',
  'comment',
  'closeAlarm',
  'notify',
  'askOperator',
  'startAutomation',
  'if',
  'switch',
  'setVariable',
  'wait',
  'waitUntil',
  'repeat',
  'parallel',
  'try',
  'end',
]);

/** Whether the run ends at a step, whatever comes after it. */
export const ends = (step: StepNode | undefined): boolean => step?.type === 'end';

const keyOf = (edge: { from: string; to: string; branch?: string | null | undefined }) =>
  JSON.stringify([edge.from, edge.branch ?? null, edge.to]);

/**
 * The flow as a list; `undefined` when a list cannot say what its edges say (two beginnings, a way back, an outcome with two
 * next steps): then the steps are shown as they stand in the document, and only the graph changes their order.
 */
export function listFlow(flow: FlowDocument): Block | undefined {
  const nodes = listOf(flow, 'nodes');
  const steps = stepsOf(flow);
  const edges = edgesOf(flow);
  if (nodes === undefined || nodes.length !== steps.length || edges === undefined) {
    return undefined;
  }
  if (steps.length === 0) {
    return edges.length === 0 ? { steps: [], exit: 'next' } : undefined;
  }
  const byId = new Map(steps.map((step) => [step.id, step]));
  const next = new Map(steps.map((step) => [step.id, new Map<string, string>()]));
  for (const edge of edges) {
    const from = next.get(edge.from);
    if (from === undefined || !byId.has(edge.to) || from.has(edge.branch ?? '')) {
      return undefined;
    }
    from.set(edge.branch ?? '', edge.to);
  }
  const order = inOrder(steps, next);
  const targets = new Set(edges.map((edge) => edge.to));
  const starts = steps.filter((step) => !targets.has(step.id));
  const start = starts[0];
  if (byId.size !== steps.length || order === undefined || start === undefined || starts.length > 1) {
    return undefined;
  }

  // What can come after a step, itself included.
  const after = new Map<string, Set<string>>();
  for (const id of [...order].reverse()) {
    after.set(id, new Set([id, ...[...(next.get(id)?.values() ?? [])].flatMap((to) => [...(after.get(to) ?? [])])]));
  }
  const rank = new Map(order.map((id, index) => [id, index]));
  const placed = new Set<string>();

  /** The steps from one on, until `stops[0]`; the other stops belong to the lists further out. */
  const walk = (from: string | undefined, stops: readonly string[]): Block => {
    const block: Block = { steps: [], exit: 'next' };
    let id = from;
    for (;;) {
      if (id === undefined) {
        // Without anything below, going on and ending are the same: what is added below later follows.
        block.exit = stops.length === 0 ? 'next' : 'stop';
        return block;
      }
      const at: string = id;
      if (at === stops[0]) {
        return block;
      }
      if (placed.has(at) || stops.some((stop) => after.get(stop)?.has(at) === true)) {
        block.exit = { at };
        return block;
      }
      placed.add(at);
      const step = byId.get(at) as StepNode;
      const branches = branchesOf(step, edges);
      const ways = next.get(at) as Map<string, string>;
      if (branches.length === 0) {
        block.steps.push({ id: at, ways: [] });
        if (ends(step)) {
          return block;
        }
        id = ways.get('');
        continue;
      }
      const meeting = meetingOf(
        branches.map((branch) => after.get(ways.get(branch) ?? '') ?? new Set()),
        rank,
        stops[0],
        after,
      );
      const inner = meeting === undefined || meeting === stops[0] ? stops : [meeting, ...stops];
      block.steps.push({
        id: at,
        ways: branches.map((branch) => ({ branch, block: walk(ways.get(branch), inner) })),
      });
      if (inner === stops) {
        return block;
      }
      id = meeting;
    }
  };
  const list = walk(start.id, []);
  // The list must say exactly what the document says, or it is not shown.
  const said = edgesFrom(list, byId, edges).map(keyOf).sort();
  const given = edges.map(keyOf).sort();
  return placed.size === steps.length && said.length === given.length && said.every((key, at) => key === given[at])
    ? list
    : undefined;
}

/** The steps so that each comes after those that lead to it; `undefined` when they lead back to themselves. */
function inOrder(steps: readonly StepNode[], next: ReadonlyMap<string, ReadonlyMap<string, string>>) {
  const open = new Map<string, number>(steps.map((step) => [step.id, 0]));
  for (const to of [...next.values()].flatMap((ways) => [...ways.values()])) {
    open.set(to, (open.get(to) ?? 0) + 1);
  }
  const ready = steps.filter((step) => open.get(step.id) === 0).map((step) => step.id);
  const order: string[] = [];
  for (let id = ready.shift(); id !== undefined; id = ready.shift()) {
    order.push(id);
    for (const to of next.get(id)?.values() ?? []) {
      const left = (open.get(to) ?? 0) - 1;
      open.set(to, left);
      if (left === 0) {
        ready.push(to);
      }
    }
  }
  return order.length === steps.length ? order : undefined;
}

/** Where the ways of a decision come together: the step most of them reach, of those the first. */
function meetingOf(
  ways: readonly ReadonlySet<string>[],
  rank: ReadonlyMap<string, number>,
  stop: string | undefined,
  after: ReadonlyMap<string, ReadonlySet<string>>,
): string | undefined {
  const reached = new Map<string, number>();
  for (const way of ways) {
    for (const id of way) {
      reached.set(id, (reached.get(id) ?? 0) + 1);
    }
  }
  const [best] = [...reached]
    .filter(([id, count]) => count > 1 && (stop === undefined || id === stop || after.get(stop)?.has(id) !== true))
    .sort((a, b) => b[1] - a[1] || (rank.get(a[0]) ?? 0) - (rank.get(b[0]) ?? 0));
  return best?.[0];
}

/** The edges a list stands for. */
function edgesFrom(
  list: Block,
  steps: ReadonlyMap<string, StepNode>,
  known: readonly FlowEdge[],
): { from: string; to: string; branch?: string }[] {
  const edges: { from: string; to: string; branch?: string }[] = [];
  const leave = (exit: Exit, below: string | undefined) =>
    exit === 'next' ? below : exit === 'stop' ? undefined : exit.at;
  const go = (block: Block, below: string | undefined) => {
    block.steps.forEach((listed, index) => {
      const following = block.steps[index + 1]?.id ?? leave(block.exit, below);
      const step = steps.get(listed.id);
      if (step !== undefined && (listed.ways.length > 0 || branchesOf(step, known).length > 0)) {
        for (const { branch, block: way } of listed.ways) {
          const to = way.steps[0]?.id ?? leave(way.exit, following);
          if (to !== undefined) {
            edges.push({ from: listed.id, to, branch });
          }
          go(way, following);
        }
      } else if (following !== undefined && !ends(step)) {
        edges.push({ from: listed.id, to: following });
      }
    });
  };
  go(list, undefined);
  return edges;
}

/** The flow with the steps and the order of `list`; steps that are the same and edges that stay are the ones it had. */
function withList(flow: FlowDocument, list: Block, nodes: StepNode[]): FlowDocument | undefined {
  const before = edgesOf(flow) ?? [];
  const wanted = edgesFrom(list, new Map(nodes.map((node) => [node.id, node])), before);
  const keys = new Set(wanted.map(keyOf));
  const kept = before.filter((edge) => keys.has(keyOf(edge)));
  const had = new Set(kept.map(keyOf));
  const edges = [...kept, ...wanted.filter((edge) => !had.has(keyOf(edge)))];
  const result: FlowDocument = { ...flow, nodes };
  if (edges.length > 0 || 'edges' in flow) {
    result['edges'] = edges;
  }
  // What a list cannot show is not written either: e.g. a step moved before one that leads to it.
  return listFlow(result) === undefined ? undefined : result;
}

const clone = (block: Block): Block => structuredClone(block);

function* blocksOf(block: Block, place: Place = {}): Generator<{ place: Place; block: Block }> {
  yield { place, block };
  for (const step of block.steps) {
    for (const way of step.ways) {
      yield* blocksOf(way.block, { step: step.id, branch: way.branch });
    }
  }
}

const blockAt = (list: Block, place: Place): Block | undefined =>
  [...blocksOf(list)].find((found) => found.place.step === place.step && found.place.branch === place.branch)?.block;

/** Puts a step into a list, before the one at `index`. */
export function insertStep(flow: FlowDocument, place: Place, index: number, step: StepNode): FlowDocument | undefined {
  const shown = listFlow(flow);
  const list = shown === undefined ? undefined : clone(shown);
  const block = list === undefined ? undefined : blockAt(list, place);
  if (list === undefined || block === undefined) {
    return undefined;
  }
  const ways = branchesOf(step).map((branch) => ({ branch, block: { steps: [], exit: 'next' as const } }));
  block.steps.splice(index, 0, { id: step.id, ways });
  return withList(flow, list, [...stepsOf(flow), step]);
}

/** The steps that go when one is taken out: itself and those of its ways. */
export function stepsUnder(flow: FlowDocument, id: string): string[] {
  const list = listFlow(flow);
  const found =
    list === undefined ? undefined : [...blocksOf(list)].flatMap(({ block }) => block.steps).find((s) => s.id === id);
  return found === undefined
    ? [id]
    : [
        id,
        ...found.ways.flatMap((way) => [...blocksOf(way.block)].flatMap(({ block }) => block.steps.map((s) => s.id))),
      ];
}

/** Takes a step out, with the steps of its ways: what led to it goes on with what came after it. */
export function removeStep(flow: FlowDocument, id: string): FlowDocument | undefined {
  const shown = listFlow(flow);
  if (shown === undefined) {
    // Not a list: the step goes with its edges, and nothing is connected that was not.
    return {
      ...flow,
      nodes: (flow['nodes'] as unknown[]).filter((node) => !isRecord(node) || node['id'] !== id),
      ...(Array.isArray(flow['edges'])
        ? { edges: (flow['edges'] as unknown[]).filter((e) => !isRecord(e) || (e['from'] !== id && e['to'] !== id)) }
        : {}),
    };
  }
  const list = clone(shown);
  const gone = new Set(stepsUnder(flow, id));
  const home = [...blocksOf(list)].find(({ block }) => block.steps.some((step) => step.id === id));
  if (home === undefined) {
    return undefined;
  }
  const at = home.block.steps.findIndex((step) => step.id === id);
  const following: Exit =
    home.block.steps[at + 1] === undefined ? home.block.exit : { at: home.block.steps[at + 1]!.id };
  home.block.steps.splice(at, 1);
  for (const { block } of blocksOf(list)) {
    if (typeof block.exit === 'object' && gone.has(block.exit.at)) {
      block.exit = following === 'next' ? 'stop' : following;
      if (following === 'next') {
        const below = belowOf(list, home.place);
        block.exit = below === undefined ? 'stop' : { at: below };
      }
    }
  }
  return withList(
    flow,
    list,
    stepsOf(flow).filter((step) => !gone.has(step.id)),
  );
}

/** The step a list goes on with when it goes on. */
function belowOf(list: Block, place: Place): string | undefined {
  if (place.step === undefined) {
    return undefined;
  }
  const home = [...blocksOf(list)].find(({ block }) => block.steps.some((step) => step.id === place.step));
  if (home === undefined) {
    return undefined;
  }
  const following = home.block.steps[home.block.steps.findIndex((step) => step.id === place.step) + 1];
  if (following !== undefined) {
    return following.id;
  }
  const { exit } = home.block;
  return exit === 'next' ? belowOf(list, home.place) : exit === 'stop' ? undefined : exit.at;
}

/** Moves a step up (`-1`) or down (`1`) in its list; `undefined` where it cannot go. */
export function moveStep(flow: FlowDocument, id: string, by: -1 | 1): FlowDocument | undefined {
  const shown = listFlow(flow);
  if (shown === undefined) {
    return undefined;
  }
  const list = clone(shown);
  const block = [...blocksOf(list)].map((found) => found.block).find((b) => b.steps.some((step) => step.id === id));
  const at = block?.steps.findIndex((step) => step.id === id) ?? -1;
  const moved = block?.steps[at];
  if (block === undefined || moved === undefined || block.steps[at + by] === undefined) {
    return undefined;
  }
  block.steps.splice(at, 1);
  block.steps.splice(at + by, 0, moved);
  return withList(flow, list, stepsOf(flow));
}

/** Says where a way of a decision goes after its last step. */
export function setExit(flow: FlowDocument, place: Place, exit: Exit): FlowDocument | undefined {
  const shown = listFlow(flow);
  const list = shown === undefined ? undefined : clone(shown);
  const block = list === undefined ? undefined : blockAt(list, place);
  if (list === undefined || block === undefined) {
    return undefined;
  }
  block.exit = exit;
  return withList(flow, list, stepsOf(flow));
}

/** Another content for a step; its id and its edges stay. */
export function changeStep(flow: FlowDocument, id: string, step: StepNode): FlowDocument {
  return {
    ...flow,
    nodes: (flow['nodes'] as unknown[]).map((node) => (isRecord(node) && node['id'] === id ? { ...step, id } : node)),
  };
}

/** Every step id of the document, also of the steps others hold: an id is used once (AUT §4). */
export function idsOf(value: unknown): Set<string> {
  const ids = new Set<string>();
  const read = (flow: unknown) => {
    for (const node of isRecord(flow) && Array.isArray(flow['nodes']) ? (flow['nodes'] as unknown[]) : []) {
      if (!isRecord(node)) {
        continue;
      }
      if (typeof node['id'] === 'string') {
        ids.add(node['id']);
      }
      read(node['body']);
      for (const branch of Array.isArray(node['branches']) ? (node['branches'] as unknown[]) : []) {
        read(branch);
      }
    }
  };
  read(value);
  return ids;
}

/** A free id for a new step: `command`, then `command2`… */
export function freeId(document: unknown, type: string): string {
  const taken = idsOf(document);
  let id = type;
  for (let count = 2; taken.has(id); count += 1) {
    id = `${type}${count}`;
  }
  return id;
}
