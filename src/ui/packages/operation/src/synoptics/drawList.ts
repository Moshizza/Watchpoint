import { actionOf, type Action } from './actions.ts';
import { lookOf } from './appearance.ts';
import { isIcon } from './icons.ts';
import { rangeOf, type Range } from './levels.ts';
import { widgetOf, type Widget } from './widgets.ts';
import { isRecord, num, pick, points, str, textOf, type Fields, type Plan, type Point } from './document.ts';

/** Where an item sits, in canvas units; rotation in degrees. */
export interface Placement {
  readonly x: number;
  readonly y: number;
  readonly rotation: number;
  readonly scale: number;
}

/** A colour of the document (`#rrggbb[aa]`) or a role the theme gives a colour. */
export type Paint = string | { readonly role: 'text' | 'muted' | 'accent' | 'surface' };

/** What is drawn, independent of the library that draws it. Coordinates are relative to the item's placement. */
export type Shape =
  | {
      readonly draw: 'rect';
      readonly x: number;
      readonly y: number;
      readonly w: number;
      readonly h: number;
      readonly fill?: Paint;
      readonly stroke?: Paint;
      readonly strokeWidth?: number;
      readonly dashed?: boolean;
    }
  | {
      readonly draw: 'ellipse';
      readonly w: number;
      readonly h: number;
      readonly fill?: Paint;
      readonly stroke?: Paint;
      readonly strokeWidth?: number;
    }
  | {
      readonly draw: 'line';
      readonly points: readonly Point[];
      readonly closed: boolean;
      readonly arrow: boolean;
      readonly fill?: Paint;
      readonly stroke?: Paint;
      readonly strokeWidth?: number;
      readonly opacity?: number;
    }
  | { readonly draw: 'icon'; readonly icon: string; readonly w: number; readonly h: number; readonly fill: Paint }
  | {
      readonly draw: 'sector';
      readonly radius: number;
      readonly angle: number;
      /** Where its middle points to, clockwise from the right. */
      readonly turn: number;
      readonly fill: Paint;
      readonly opacity: number;
    }
  | {
      readonly draw: 'text';
      readonly x: number;
      readonly y: number;
      readonly width?: number;
      readonly text: string;
      readonly size: number;
      readonly bold: boolean;
      readonly align: 'start' | 'center' | 'end';
      readonly fill: Paint;
    }
  /** The symbol of a device in its state; the state comes with the live data, and is unknown until then. */
  | { readonly draw: 'symbol'; readonly device: string; readonly symbol: string | undefined; readonly size: number }
  | { readonly draw: 'picture'; readonly file: string; readonly w: number; readonly h: number };

export interface ValueBinding {
  readonly property: string;
  readonly decimals: number | undefined;
  readonly prefix: string;
  readonly suffix: string;
}

export interface DrawItem {
  /** The element's id; of an element inside a group or smart symbol, with the ids above it. */
  readonly id: string;
  readonly type: string;
  readonly placement: Placement;
  readonly shapes: readonly Shape[];
  /** The zoom range in which the item is drawn: of the element and its layer. */
  readonly minZoom: number;
  readonly maxZoom: number;
  /** What the list beside the drawing calls it; empty for decoration. */
  readonly label: string;
  /** Drawn only from the zoom at which labels show. */
  readonly labelShape: Shape | undefined;
  readonly device: string | undefined;
  /** Of a zone: the location it stands for, or the devices. */
  readonly location: string | undefined;
  readonly members: readonly string[];
  /** Of a device element: the symbol it names, when it names one. */
  readonly symbol: string | undefined;
  /** Of a value element: what it reads. */
  readonly value: ValueBinding | undefined;
  /** Of a sparkline: the window of its line, in minutes, and its limits. */
  readonly trend:
    { readonly minutes: number; readonly min: number | undefined; readonly max: number | undefined } | undefined;
  /** Of a gauge and a bar: its ends and limits. */
  readonly range: Range | undefined;
  /** The element's appearance rules (§4.2), as written. */
  readonly appearance: unknown;
  readonly visibleWhen: unknown;
  /** What a click does; `undefined` for an element that does nothing. */
  readonly action: Action | undefined;
  /** Of a widget drawn over the plan. */
  readonly widget: Widget | undefined;
}

export interface DrawOptions {
  readonly culture: string;
  /** Translates the words the drawing adds itself. */
  readonly words: { readonly deleted: string; readonly unavailable: string; readonly broken: string };
  /** For who reads the plan: without what a group around it hides. The editor shows everything. */
  readonly leaveOutHidden?: boolean;
}

const role = (r: 'text' | 'muted' | 'accent' | 'surface'): Paint => ({ role: r });
const paint = (value: unknown, otherwise: Paint): Paint => str(value) ?? otherwise;

const size = (e: Fields, w: number, h: number) => ({ w: num(e.w, w), h: num(e.h, h) });

function caption(e: Fields, options: DrawOptions, below: number): Shape | undefined {
  const text = pick(textOf(e.label), options.culture);
  return text === ''
    ? undefined
    : { draw: 'text', x: -100, y: below, width: 200, text, size: 14, bold: false, align: 'center', fill: role('text') };
}

function box(w: number, h: number, text: string, dashed = false): Shape[] {
  return [
    { draw: 'rect', x: 0, y: 0, w, h, fill: role('surface'), stroke: role('muted'), strokeWidth: 1, dashed },
    { draw: 'text', x: 0, y: h / 2 - 7, width: w, text, size: 13, bold: false, align: 'center', fill: role('text') },
  ];
}

/** What one element draws; throws for one that cannot be read, which the caller turns into a placeholder. */
function shapesOf(e: Fields, options: DrawOptions): Shape[] {
  const words = options.words;
  switch (e.type) {
    case 'device': {
      const device = str(e.device);
      if (device === undefined) {
        throw new Error('device element without a device');
      }
      return [{ draw: 'symbol', device, symbol: str(e.symbol), size: num(e.size, 32) }];
    }
    case 'zone': {
      const at = points(e.points);
      if (at.length < 3) {
        throw new Error('zone without a polygon');
      }
      return [
        {
          draw: 'line',
          points: at,
          closed: true,
          arrow: false,
          fill: role('muted'),
          stroke: role('muted'),
          strokeWidth: 1,
          opacity: num(e.opacity, 0.2),
        },
      ];
    }
    case 'cameraCone':
      return [
        {
          draw: 'sector',
          radius: num(e.range, 100),
          angle: num(e.fov, 90),
          turn: typeof e.azimuth === 'number' ? e.azimuth - 90 : 0,
          fill: role('accent'),
          opacity: 0.2,
        },
      ];
    case 'shape': {
      const stroke = paint(e.stroke, role('text'));
      const fill = str(e.fill);
      const strokeWidth = num(e.strokeWidth, 1);
      const filled = fill === undefined ? {} : { fill };
      const kind = str(e.shape);
      if (kind === 'rect' || kind === 'ellipse') {
        const { w, h } = size(e, 100, 100);
        return kind === 'rect'
          ? [{ draw: 'rect', x: 0, y: 0, w, h, stroke, strokeWidth, ...filled }]
          : [{ draw: 'ellipse', w, h, stroke, strokeWidth, ...filled }];
      }
      const at = points(e.points);
      return [
        {
          draw: 'line',
          points:
            at.length > 1
              ? at
              : [
                  [0, 0],
                  [num(e.w, 100), num(e.h, 0)],
                ],
          closed: kind === 'polygon',
          arrow: kind === 'arrow',
          stroke,
          strokeWidth,
          ...filled,
        },
      ];
    }
    case 'text': {
      const { w } = size(e, 200, 0);
      const align = str(e.align);
      return [
        {
          draw: 'text',
          x: 0,
          y: 0,
          width: w,
          text: pick(textOf(e.text), options.culture),
          size: num(e.fontSize, 16),
          bold: e.weight === 'bold',
          align: align === 'center' || align === 'end' ? align : 'start',
          fill: paint(e.colour, role('text')),
        },
      ];
    }
    case 'image': {
      const file = str(e.file);
      if (file === undefined) {
        throw new Error('image without a file');
      }
      return [{ draw: 'picture', file, ...size(e, 100, 100) }];
    }
    case 'icon': {
      const { w, h } = size(e, 24, 24);
      const [icon, fill] = [str(e.icon), paint(e.colour, role('muted'))];
      return [isIcon(icon) ? { draw: 'icon', icon, w, h, fill } : { draw: 'ellipse', w, h, fill }];
    }
    case 'link':
    case 'commandButton':
    case 'automationButton': {
      const { w, h } = size(e, 120, 40);
      const text =
        pick(textOf(e.text), options.culture) || pick(textOf(e.label), options.culture) || (str(e.command) ?? '');
      return box(w, h, text);
    }
    case 'bar':
    case 'sparkline': {
      // The reading above, the bar or the line below it.
      const { w, h } = size(e, 120, 40);
      return box(w, h, '—').map((shape) => (shape.draw === 'text' ? { ...shape, y: 3 } : shape));
    }
    case 'gauge': {
      // The reading inside the arc.
      const { w, h } = size(e, 120, 40);
      return box(w, h, '—').map((shape) => (shape.draw === 'text' ? { ...shape, y: h - 17 } : shape));
    }
    case 'value': {
      // Without a reading there is no number to show: a dash, never a zero.
      const { w, h } = size(e, 120, 40);
      return box(w, h, '—');
    }
    case 'widget': {
      const { w, h } = size(e, 240, 160);
      const file = str(e.file);
      if (e.widget === 'image' && file !== undefined) {
        return [{ draw: 'picture', file, w, h }];
      }
      // A widget drawn over the plan has its box only: what it says is put on it as text.
      if (widgetOf(e) !== undefined) {
        return box(w, h, '');
      }
      return box(w, h, e.widget === 'text' ? pick(textOf(e.text), options.culture) : words.unavailable, true);
    }
    case 'missing': {
      const at = points(e.points);
      if (at.length > 1) {
        return [{ draw: 'line', points: at, closed: true, arrow: false, stroke: role('muted'), strokeWidth: 2 }];
      }
      const { w, h } = size(e, 32, 32);
      return box(w, h, '?', true);
    }
    default:
      throw new Error(`unknown element type`);
  }
}

const placementOf = (e: Fields): Placement => ({
  x: num(e.x, 0),
  y: num(e.y, 0),
  rotation: num(e.rotation, 0),
  scale: num(e.scale, 1),
});

function within(outer: Placement, inner: Placement): Placement {
  const turn = (outer.rotation * Math.PI) / 180;
  const x = inner.x * outer.scale;
  const y = inner.y * outer.scale;
  return {
    x: outer.x + x * Math.cos(turn) - y * Math.sin(turn),
    y: outer.y + x * Math.sin(turn) + y * Math.cos(turn),
    rotation: outer.rotation + inner.rotation,
    scale: outer.scale * inner.scale,
  };
}

function valueOf(e: Fields): ValueBinding | undefined {
  const property = str(e.property);
  const format = isRecord(e.format) ? (e.format as Readonly<Record<string, unknown>>) : {};
  const decimals = format['decimals'];
  return property === undefined
    ? undefined
    : {
        property,
        decimals: typeof decimals === 'number' ? decimals : undefined,
        prefix: str(e.prefix) ?? '',
        suffix: str(e.suffix) ?? '',
      };
}

const optional = (value: unknown) => (typeof value === 'number' ? value : undefined);

/** A day when the element names no window, and never more (spec SYN §4). */
const trendBinding = (e: Fields) => ({
  minutes: Math.min(1_440, Math.max(1, num(e.window, 1_440))),
  min: optional(e.min),
  max: optional(e.max),
});

/** What stands for an element that cannot be read, on the drawing and in the list beside it. */
function placeholder(id: string, placement: Placement, options: DrawOptions): DrawItem {
  return {
    id,
    type: 'broken',
    placement,
    shapes: box(32, 32, '!', true),
    minZoom: 0,
    maxZoom: Infinity,
    label: options.words.broken,
    labelShape: undefined,
    device: undefined,
    ...plain,
  };
}

/** What an item that nothing drives holds. */
const plain = {
  location: undefined,
  members: [],
  symbol: undefined,
  value: undefined,
  trend: undefined,
  range: undefined,
  appearance: undefined,
  visibleWhen: undefined,
  action: undefined,
  widget: undefined,
} as const;

/**
 * Whether a group or smart symbol instance hides what is in it. It has no device, so its condition does not follow live
 * data: it is said once, as for an element without a device. What cannot be said is shown.
 */
const hides = (e: Fields) =>
  (e.type === 'group' || e.type === 'smartSymbolInstance') &&
  !lookOf({ appearance: undefined, visibleWhen: e.visibleWhen }, undefined, () => undefined).visible;

const isEmpty = (value: unknown) => value === undefined || value === null || value === '';

/** Puts the parameters of an instance where the definition names a slot (`$name`). */
function filled(e: Fields, parameters: Readonly<Record<string, unknown>>): Fields {
  return Object.fromEntries(
    Object.entries(e).map(([key, value]) => [
      key,
      typeof value === 'string' && value.startsWith('$') ? parameters[value.slice(1)] : value,
    ]),
  );
}

/**
 * The items of a plan, in drawing order (layer by layer, then as written). The canvas and the list beside it are both
 * made from this, so that they never differ. An element that cannot be read becomes a placeholder, reported once through
 * `onBroken`; the others are drawn.
 */
export function drawList(
  plan: Plan,
  options: DrawOptions,
  onBroken: (id: string, cause: unknown) => void = () => undefined,
): DrawItem[] {
  const layers = new Map(plan.layers.map((l, order) => [l.id, { ...l, order }]));
  const byId = new Map(plan.elements.map((e) => [e.id, e]));
  const grouped = new Set(
    plan.elements.flatMap((e) =>
      e.type === 'group' && Array.isArray(e.children) ? e.children.filter((c) => c !== e.id) : [],
    ),
  );
  const items: { order: number; item: DrawItem }[] = [];

  const add = (
    e: Fields,
    id: string,
    order: number,
    zoom: readonly [number, number],
    outer: Placement | undefined,
    seen: ReadonlySet<string>,
  ) => {
    if (options.leaveOutHidden === true && hides(e)) {
      return;
    }
    const own = placementOf(e);
    const placement = outer === undefined ? own : within(outer, own);
    const range = [Math.max(zoom[0], num(e.minZoom, 0)), Math.min(zoom[1], num(e.maxZoom, Infinity))] as const;
    if (e.type === 'group') {
      for (const child of Array.isArray(e.children) ? e.children : []) {
        const found = typeof child === 'string' && !seen.has(child) ? byId.get(child) : undefined;
        if (found !== undefined) {
          const layer = layers.get(found.layer);
          if (layer?.visible !== false) {
            const narrowed = [
              Math.max(range[0], layer?.minZoom ?? 0),
              Math.min(range[1], layer?.maxZoom ?? Infinity),
            ] as const;
            add(found, found.id, order, narrowed, placement, new Set([...seen, found.id]));
          }
        }
      }
      return;
    }
    if (e.type === 'smartSymbolInstance') {
      const parameters = isRecord(e.parameters) ? (e.parameters as Readonly<Record<string, unknown>>) : {};
      const parts = plan.smartSymbols.get(str(e.definition) ?? '');
      if (parts !== undefined) {
        parts.forEach((part, i) => {
          // A definition holds no instance or group, so this does not go deeper.
          // A part whose slot is empty is left out: the others are drawn.
          const empty = Object.values(part).some(
            (value) => typeof value === 'string' && value.startsWith('$') && isEmpty(parameters[value.slice(1)]),
          );
          if (part.type !== 'smartSymbolInstance' && part.type !== 'group' && !empty) {
            add(filled(part, parameters), `${id}/${i}`, order, range, placement, seen);
          }
        });
        return;
      }
    }
    let shapes: Shape[];
    let labelShape: Shape | undefined;
    try {
      shapes = shapesOf(e, options);
      labelShape =
        e.type === 'device' && e.showLabel !== false ? caption(e, options, num(e.size, 32) / 2 + 4) : undefined;
    } catch (cause) {
      onBroken(id, cause);
      const broken = placeholder(id, placement, options);
      items.push({ order, item: { ...broken, minZoom: range[0], maxZoom: range[1] } });
      return;
    }
    const type = str(e.type) ?? '';
    const label =
      pick(textOf(e.label), options.culture) ||
      pick(textOf(e.text), options.culture) ||
      (type === 'missing' ? options.words.deleted : type === 'device' ? '' : (str(e.command) ?? ''));
    items.push({
      order,
      item: {
        id,
        type,
        placement,
        shapes,
        minZoom: range[0],
        maxZoom: range[1],
        label,
        labelShape,
        device: str(e.device),
        location: type === 'zone' ? str(e.location) : undefined,
        members:
          type === 'zone' && Array.isArray(e.devices)
            ? e.devices.filter((d): d is string => typeof d === 'string')
            : [],
        symbol: type === 'device' ? str(e.symbol) : undefined,
        value: ['value', 'sparkline', 'gauge', 'bar'].includes(type) ? valueOf(e) : undefined,
        range: type === 'gauge' || type === 'bar' ? rangeOf(e) : undefined,
        trend: type === 'sparkline' ? trendBinding(e) : undefined,
        appearance: e.appearance,
        visibleWhen: e.visibleWhen,
        action: actionOf(e, options.culture),
        widget: widgetOf(e, options.culture),
      },
    });
  };

  for (const e of plan.elements) {
    const layer = layers.get(e.layer);
    if (!grouped.has(e.id) && layer?.visible !== false) {
      add(
        e,
        e.id,
        layer?.order ?? layers.size,
        [layer?.minZoom ?? 0, layer?.maxZoom ?? Infinity],
        undefined,
        new Set([e.id]),
      );
    }
  }
  // Groups that hold each other are reached from nowhere: said and shown, not left out in silence.
  const reached = new Set<string>();
  const reach = (id: unknown) => {
    const found = typeof id === 'string' && !reached.has(id) ? byId.get(id) : undefined;
    if (found !== undefined) {
      reached.add(found.id);
      if (found.type === 'group' && Array.isArray(found.children)) {
        found.children.forEach(reach);
      }
    }
  };
  plan.elements
    .filter((e) => !grouped.has(e.id))
    .forEach((e) => {
      reach(e.id);
    });
  for (const e of plan.elements) {
    if (!reached.has(e.id)) {
      reach(e.id);
      onBroken(e.id, new Error('groups that hold each other'));
      items.push({
        order: layers.get(e.layer)?.order ?? layers.size,
        item: placeholder(e.id, placementOf(e), options),
      });
    }
  }
  return items.sort((a, b) => a.order - b.order).map((i) => i.item);
}
