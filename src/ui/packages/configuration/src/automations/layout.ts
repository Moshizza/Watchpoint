import { Graph, layout } from '@dagrejs/dagre';
import { edgesOf, stepsOf, type FlowDocument } from './flow.ts';
import { positionOf, type Point } from './graph.ts';

/** The size of a step in the drawing. All have the same, so that nothing moves when a text changes. */
export const stepSize = { width: 220, height: 64 };
const gap = { across: 40, down: 56 };

export interface Route {
  /** Where the way bends, between its two steps. */
  bends: readonly Point[];
  label: Point;
}
export interface Drawn {
  places: Map<string, Point>;
  /** The ways that go around steps, by `wayId`. A way of a step that stands where somebody put it has none. */
  routes: Map<string, Route>;
}

export const wayId = (way: { from: string; branch?: string | null | undefined }) =>
  JSON.stringify([way.from, way.branch ?? null]);

/** From the top down: each step below those that lead to it (dagre). */
function laidOut(flow: FlowDocument): Drawn {
  const graph = new Graph({ multigraph: true });
  graph.setGraph({ rankdir: 'TB', nodesep: gap.across, ranksep: gap.down });
  const steps = stepsOf(flow);
  const ids = new Set(steps.map((step) => step.id));
  for (const id of ids) {
    graph.setNode(id, { ...stepSize });
  }
  const edges = (edgesOf(flow) ?? []).filter((edge) => ids.has(edge.from) && ids.has(edge.to));
  for (const edge of edges) {
    // A way with a name gets room for it.
    const label = edge.branch == null ? {} : { width: 80, height: 20, labelpos: 'c' };
    graph.setEdge(edge.from, edge.to, label, wayId(edge));
  }
  layout(graph);
  const middle = new Map([...ids].map((id) => [id, graph.node(id) as Point]));
  const rows = new Set([...middle.values()].map((point) => Math.round(point.y)));
  const half = stepSize.height / 2;
  return {
    // dagre gives the middle.
    places: new Map([...middle].map(([id, { x, y }]) => [id, { x: x - stepSize.width / 2, y: y - half }])),
    routes: new Map(
      edges.map((edge) => {
        const { points = [], ...label } = graph.edge(edge.from, edge.to, wayId(edge)) as Partial<Point> & {
          points?: Point[];
        };
        // Beside steps a way goes straight down, so that it does not cut their corners.
        const bends = points.slice(1, -1).flatMap(({ x, y }) =>
          rows.has(Math.round(y))
            ? [
                { x, y: y - half },
                { x, y: y + half },
              ]
            : [{ x, y }],
        );
        const at = bends[Math.floor(bends.length / 2)] ?? { x: 0, y: 0 };
        return [wayId(edge), { bends, label: { x: label.x ?? at.x, y: label.y ?? at.y } }];
      }),
    ),
  };
}

const overlap = (a: Point, b: Point) => Math.abs(a.x - b.x) < stepSize.width && Math.abs(a.y - b.y) < stepSize.height;

/** Where every step stands: where somebody put it, else where it is laid out, moved down until it covers no other. */
export function drawn(flow: FlowDocument): Drawn {
  const steps = stepsOf(flow);
  const places = new Map(
    steps.flatMap((step) => {
      const point = positionOf(step);
      return point === undefined ? [] : [[step.id, point] as const];
    }),
  );
  if (places.size === new Set(steps.map((step) => step.id)).size) {
    return { places, routes: new Map() };
  }
  const laid = laidOut(flow);
  const byHand = [...places.values()];
  for (const [id, first] of laid.places) {
    if (places.has(id)) {
      continue;
    }
    let point = first;
    for (let hit = byHand.find((other) => overlap(other, point)); hit !== undefined;) {
      const below: Point = { x: point.x, y: hit.y + stepSize.height + gap.down / 2 };
      point = below;
      hit = byHand.find((other) => overlap(other, below));
    }
    if (point !== first) {
      byHand.push(point);
    }
    places.set(id, point);
  }
  const stays = (id: string) => places.get(id) === laid.places.get(id);
  const routes = new Map(
    (edgesOf(flow) ?? []).flatMap((edge) => {
      const route = laid.routes.get(wayId(edge));
      return route !== undefined && stays(edge.from) && stays(edge.to) ? [[wayId(edge), route] as const] : [];
    }),
  );
  return { places, routes };
}
