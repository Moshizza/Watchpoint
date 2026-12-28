import { num, points, type Point } from '@watchpoint/operation/synoptics';
import { each, place, sizingOf, turned } from './commands.ts';
import type { PlanElement } from './document.ts';
import { mostCorners } from './drawing.ts';
import type { Command } from './history.ts';
import type { At } from './picking.ts';

/** Whether the last corner is joined to the first one. */
const isArea = (e: PlanElement) => e.type === 'zone' || e['shape' as keyof PlanElement] === 'polygon';
export const fewestCorners = (e: PlanElement) => (isArea(e) ? 3 : 2);

/** The corners of an element where they are on the plan; none of what is not made of corners. */
export function cornersOn(e: PlanElement | undefined): At[] {
  if (e === undefined || sizingOf(e) !== 'points') {
    return [];
  }
  const scale = num(e.scale, 1);
  return points(e.points).map(([px, py]) => {
    const [x, y] = turned(px * scale, py * scale, num(e.rotation, 0));
    return { x: num(e.x, 0) + x, y: num(e.y, 0) + y };
  });
}

const withPoints = (id: string, change: (e: PlanElement, corners: readonly Point[]) => readonly Point[]): Command => {
  return (document) => {
    const element = document.elements.find((e) => e.id === id);
    const before = element === undefined || sizingOf(element) !== 'points' ? [] : points(element.points);
    const after = element === undefined ? before : change(element, before);
    return after === before ? document : each([id], (e) => ({ ...e, points: after }))(document);
  };
};

/** Moves one corner by a way on the plan; the others stay where they are. */
export const moveCorner = (id: string, index: number, dx: number, dy: number): Command =>
  withPoints(id, (e, corners) => {
    const scale = num(e.scale, 1);
    const [x, y] = turned(dx / scale, dy / scale, -num(e.rotation, 0));
    return corners[index] === undefined || (dx === 0 && dy === 0)
      ? corners
      : corners.map(([px, py], i) => (i === index ? [place(px + x), place(py + y)] : [px, py]));
  });

/** The corner after one: of an area the first one comes after the last. */
const nextOf = (e: PlanElement, corners: readonly Point[], index: number) =>
  corners[index + 1] ?? (isArea(e) ? corners[0] : undefined);
export const canSplit = (e: PlanElement, index: number) => {
  const corners = points(e.points);
  return nextOf(e, corners, index) !== undefined && corners.length < mostCorners;
};

/** Adds a corner in the middle between one and the next. */
export const splitCorner = (id: string, index: number): Command =>
  withPoints(id, (e, corners) => {
    const [from, to] = [corners[index], nextOf(e, corners, index)];
    return from === undefined || to === undefined || !canSplit(e, index)
      ? corners
      : corners.toSpliced(index + 1, 0, [place((from[0] + to[0]) / 2), place((from[1] + to[1]) / 2)]);
  });

export const removeCorner = (id: string, index: number): Command =>
  withPoints(id, (e, corners) =>
    corners[index] === undefined || corners.length <= fewestCorners(e) ? corners : corners.toSpliced(index, 1),
  );
