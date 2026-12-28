import { num, ownBoundsOf, points, type Box, type DrawItem, type Text } from '@watchpoint/operation/synoptics';
import { storedName } from '../shared/storedName.ts';
import { changeable, childrenOf, withChildren, type PlanDocument, type PlanElement } from './document.ts';
import type { Command } from './history.ts';

/** Positions are kept to a hundredth of a unit: finer is noise of the pointer. */
export const tidy = (value: number) => Math.round(value * 100) / 100;

/** The limits of the plan format (`schemas/synoptic.schema.json`). */
const furthest = 1_000_000;
export const largest = 100_000;
export const place = (value: number) => tidy(Math.min(furthest, Math.max(-furthest, value)));
const length = (value: number) => tidy(Math.min(largest, Math.max(0.01, value)));

export const centreOf = (box: Box) => ({ x: (box.left + box.right) / 2, y: (box.top + box.bottom) / 2 });

/** Changes the elements that may be changed; the others, and the document when none is, stay the same objects. */
export function each(ids: Iterable<string>, change: (element: PlanElement) => PlanElement): Command {
  return (document) => {
    const wanted = changeable(document, ids);
    return wanted.size === 0
      ? document
      : { ...document, elements: document.elements.map((e) => (wanted.has(e.id) ? change(e) : e)) };
  };
}

export const moveBy = (ids: Iterable<string>, dx: number, dy: number): Command =>
  dx === 0 && dy === 0
    ? (document) => document
    : each(ids, (e) => ({ ...e, x: place(num(e.x, 0) + dx), y: place(num(e.y, 0) + dy) }));

/** A way on the plan, turned by an angle. */
export function turned(x: number, y: number, degrees: number): readonly [number, number] {
  const turn = (degrees * Math.PI) / 180;
  return [x * Math.cos(turn) - y * Math.sin(turn), x * Math.sin(turn) + y * Math.cos(turn)];
}

/** Turns around a point: each element goes around it and turns with it. */
export function rotateBy(ids: Iterable<string>, degrees: number, around: { x: number; y: number }): Command {
  return degrees === 0
    ? (document) => document
    : each(ids, (e) => {
        const [x, y] = turned(num(e.x, 0) - around.x, num(e.y, 0) - around.y, degrees);
        const rotation = (((num(e.rotation, 0) + degrees) % 360) + 360) % 360;
        return { ...e, x: place(around.x + x), y: place(around.y + y), rotation: tidy(rotation) % 360 };
      });
}

/** What of an element holds its size. */
type Sizing = 'box' | 'width' | 'points' | 'size' | 'range' | 'scale';

export function sizingOf(e: PlanElement): Sizing {
  switch (e.type) {
    case 'device':
      return 'size';
    case 'cameraCone':
      return 'range';
    case 'group':
    case 'smartSymbolInstance':
      return 'scale';
    case 'text':
      return 'width';
    case 'zone':
      return 'points';
    case 'shape':
      return points(e.points).length > 1 ? 'points' : 'box';
    default:
      return 'box';
  }
}

/** Whether both sides change together: its size is one number. */
export const isUniform = (e: PlanElement) => ['size', 'range', 'scale'].includes(sizingOf(e));

/** The element with its size multiplied; `own` is its box as drawn, where a size that is not written comes from. */
function sized(e: PlanElement, own: Box, sx: number, sy: number): PlanElement {
  switch (sizingOf(e)) {
    case 'size':
      return { ...e, size: length((own.right - own.left) * sx) };
    case 'range':
      return { ...e, range: length(own.right * sx) };
    case 'scale':
      return { ...e, scale: length(num(e.scale, 1) * sx) };
    case 'points':
      return { ...e, points: points(e.points).map(([x, y]) => [place(x * sx), place(y * sy)]) };
    case 'width':
      return { ...e, w: length((own.right - own.left) * sx) };
    case 'box': {
      const height = own.bottom - own.top;
      return {
        ...e,
        w: length((own.right - own.left) * sx),
        // A flat line has no height to change.
        ...(height === 0 ? {} : { h: length(height * sy) }),
      };
    }
  }
}

/** A side or corner that is pulled: -1 the left or upper side, 1 the right or lower one, 0 neither. */
export interface Handle {
  readonly x: -1 | 0 | 1;
  readonly y: -1 | 0 | 1;
}

/** The smallest side a pull leaves, in units of the plan. */
const smallest = 1;

/**
 * Pulls one element by a handle, by a way on the plan. What is opposite of the handle stays where it is, also when the
 * element is turned.
 */
export function pull(item: DrawItem, handle: Handle, dx: number, dy: number): Command {
  const own = ownBoundsOf(item);
  const { rotation, scale } = item.placement;
  const [lx, ly] = turned(dx / scale, dy / scale, -rotation);
  const [w, h] = [own.right - own.left, own.bottom - own.top];
  const factor = (side: number, by: number) => (side === 0 ? 1 : Math.max(smallest, side + by) / side);
  return each([item.id], (e) => {
    let sx = handle.x === 0 ? 1 : factor(w, lx * handle.x);
    let sy = handle.y === 0 ? 1 : factor(h, ly * handle.y);
    const sizing = sizingOf(e);
    if (isUniform(e)) {
      sx = handle.x === 0 ? sy : handle.y === 0 ? sx : Math.max(sx, sy);
      sy = sx;
    } else if (sizing === 'width') {
      sy = 1;
    }
    if (sx === 1 && sy === 1) {
      return e;
    }
    // The point that stays: opposite of the handle, the middle of a side that is not pulled.
    const fixed = (at: -1 | 0 | 1, low: number, high: number) => (at === 0 ? (low + high) / 2 : at === 1 ? low : high);
    const fx = isUniform(e) || handle.x !== 0 ? fixed(handle.x, own.left, own.right) : 0;
    const fy = isUniform(e) || handle.y !== 0 ? fixed(handle.y, own.top, own.bottom) : 0;
    const [mx, my] = turned(fx * (1 - sx) * scale, fy * (1 - sy) * scale, rotation);
    return { ...sized(e, own, sx, sy), x: place(num(e.x, 0) + mx), y: place(num(e.y, 0) + my) };
  });
}

/** Makes several elements, or a group, larger or smaller as a picture: distances, sizes and texts alike. */
export function scaleBy(
  items: ReadonlyMap<string, DrawItem>,
  ids: Iterable<string>,
  factor: number,
  fixed: { x: number; y: number },
): Command {
  return factor === 1 || factor <= 0
    ? (document) => document
    : each(ids, (e) => {
        const item = items.get(e.id);
        const larger = item === undefined && sizingOf(e) !== 'scale' ? e : sized(e, boundsOr(item), factor, factor);
        return {
          ...larger,
          ...(e.type === 'text' ? { fontSize: length(num(e.fontSize, 16) * factor) } : {}),
          x: place(fixed.x + (num(e.x, 0) - fixed.x) * factor),
          y: place(fixed.y + (num(e.y, 0) - fixed.y) * factor),
        };
      });
}

const boundsOr = (item: DrawItem | undefined): Box =>
  item === undefined ? { left: 0, top: 0, right: 0, bottom: 0 } : ownBoundsOf(item);

/** Takes elements out, a group with what is in it; a group left without a child goes too. */
export function remove(ids: Iterable<string>): Command {
  return (document) => {
    const going = withChildren(document, changeable(document, ids));
    if (going.size === 0) {
      return document;
    }
    const elements = document.elements.flatMap((e): PlanElement[] => {
      if (going.has(e.id)) {
        return [];
      }
      const children = childrenOf(e);
      if (!children.some((child) => going.has(child))) {
        return [e];
      }
      const left = children.filter((child) => !going.has(child));
      return left.length === 0 ? [] : [{ ...e, children: left }];
    });
    return { ...document, elements };
  };
}

/** What a person says about the plan as a whole. */
export interface PlanSettings {
  readonly name: Text;
  readonly location: string | undefined;
  readonly width: number;
  readonly height: number;
}

export function setPlan(to: PlanSettings): Command {
  return (document) => {
    const next: { -readonly [K in keyof PlanDocument]: PlanDocument[K] } = {
      ...document,
      name: to.name,
      canvas: { ...document.canvas, width: to.width, height: to.height },
    };
    if (to.location === undefined) {
      delete next.location;
    } else {
      next.location = to.location;
    }
    return next;
  };
}

/** What `canvas.background` holds. */
export interface PlanBackground {
  readonly file: string;
  readonly kind: 'tiles' | 'svg' | 'image';
  readonly opacity?: number;
  /** On a white sheet, for a drawing without a ground of its own. */
  readonly ground?: 'light';
}

export interface Size {
  readonly width: number;
  readonly height: number;
}

/** Whether two pictures have the same proportions, but for the pixel lost by rounding. */
export const sameShape = (a: Size, b: Size) => Math.abs((a.width * b.height) / b.width - a.height) <= 1;

/**
 * The scale of a plan under another picture, when that shows the same area. With other proportions no scale is right any
 * more: neither for a plan of the new size nor for a picture that is stretched.
 */
export function scaleUnder(document: PlanDocument, picture: Size | undefined, asPicture: boolean): number | undefined {
  const { canvas } = document;
  const now = num(canvas['scaleMetersPerUnit'], 0);
  if (now <= 0 || picture === undefined || !sameShape(picture, canvas)) {
    return undefined;
  }
  return asPicture ? Number(((now * canvas.width) / picture.width).toPrecision(6)) : now;
}

/** Another picture under the plan, whose size the plan takes or not. The elements stay where they are. */
export const setPicture =
  (background: PlanBackground, picture: Size | undefined, asPicture: boolean): Command =>
  (document) => {
    const canvas: Record<string, unknown> & PlanDocument['canvas'] = {
      ...document.canvas,
      ...(asPicture ? picture : undefined),
      background,
    };
    const scale = scaleUnder(document, picture, asPicture);
    if (scale === undefined) {
      delete canvas['scaleMetersPerUnit'];
    } else {
      canvas['scaleMetersPerUnit'] = scale;
    }
    return { ...document, canvas };
  };

/** The background as it is with something else said of it, or none. */
export const setBackground =
  (background: PlanBackground | undefined): Command =>
  (document) => {
    const canvas: Record<string, unknown> & PlanDocument['canvas'] = { ...document.canvas };
    if (background === undefined) {
      delete canvas['background'];
    } else {
      canvas['background'] = background;
    }
    return { ...document, canvas };
  };

/** How many metres one unit of the plan is. */
export const setScale =
  (metersPerUnit: number): Command =>
  (document) => ({ ...document, canvas: { ...document.canvas, scaleMetersPerUnit: metersPerUnit } });

/** The name of a copy, in every language the original has. */
export function copyName(name: Text, copied: (name: string) => string): Text {
  return Object.fromEntries(
    Object.entries(name).flatMap(([language, text]) =>
      text === undefined ? [] : [[language, storedName(copied(text))]],
    ),
  );
}
