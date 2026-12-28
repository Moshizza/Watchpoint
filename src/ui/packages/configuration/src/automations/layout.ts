import { Graph, layout } from '@dagrejs/dagre';
import { edgesOf, stepsOf, type FlowDocument } from './flow.ts';
import { positionOf, type Point } from './graph.ts';

/** The size of a step in the drawing. All have the same, so that nothing moves when a text changes. */
export const stepSize = { width: 220, height: 64 };
const gap = { across: 40, down: 56 };

/** From the top down: each step below those that lead to it (dagre). */
function laidOut(flow: FlowDocument): Map<string, Point> {
  const graph = new Graph({ multigraph: true });
  graph.setGraph({ rankdir: 'TB', nodesep: gap.across, ranksep: gap.down });
  graph.setDefaultEdgeLabel(() => ({}));
  const steps = stepsOf(flow);
  const ids = new Set(steps.map((step) => step.id));
  for (const id of ids) {
    graph.setNode(id, { ...stepSize });
  }
  for (const edge of edgesOf(flow) ?? []) {
    if (ids.has(edge.from) && ids.has(edge.to)) {
      graph.setEdge(edge.from, edge.to, {}, edge.branch ?? '');
    }
  }
  layout(graph);
  return new Map(
    [...ids].map((id) => {
      const { x = 0, y = 0 } = graph.node(id) as Partial<Point>;
      // dagre gives the middle.
      return [id, { x: x - stepSize.width / 2, y: y - stepSize.height / 2 }];
    }),
  );
}

const overlap = (a: Point, b: Point) => Math.abs(a.x - b.x) < stepSize.width && Math.abs(a.y - b.y) < stepSize.height;

/** Where every step stands: where somebody put it, else where it is laid out, moved down until it covers no other. */
export function placesOf(flow: FlowDocument): Map<string, Point> {
  const steps = stepsOf(flow);
  const places = new Map(
    steps.flatMap((step) => {
      const point = positionOf(step);
      return point === undefined ? [] : [[step.id, point] as const];
    }),
  );
  if (places.size === new Set(steps.map((step) => step.id)).size) {
    return places;
  }
  const byHand = [...places.values()];
  for (const [id, laid] of laidOut(flow)) {
    if (places.has(id)) {
      continue;
    }
    let point = laid;
    for (let hit = byHand.find((other) => overlap(other, point)); hit !== undefined;) {
      const below: Point = { x: point.x, y: hit.y + stepSize.height + gap.down / 2 };
      point = below;
      hit = byHand.find((other) => overlap(other, below));
    }
    if (point !== laid) {
      byHand.push(point);
    }
    places.set(id, point);
  }
  return places;
}
