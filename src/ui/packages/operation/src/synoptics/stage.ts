import Konva from 'konva';
import type { DrawItem, Paint, Shape } from './drawList.ts';
import type { LiveLook } from './looks.ts';
import { filePath, symbolPath, tilePath, type Pictures } from './pictures.ts';
import { levelFor, tilesIn, type Pyramid } from './tiles.ts';

export type Background =
  | { readonly kind: 'tiles'; readonly file: string; readonly pyramid: Pyramid; readonly opacity: number }
  | { readonly kind: 'picture'; readonly file: string; readonly vector: boolean; readonly opacity: number };

export interface Scene {
  readonly width: number;
  readonly height: number;
  readonly items: readonly DrawItem[];
  readonly background: Background | undefined;
  readonly symbolsFrom: number;
  readonly labelsFrom: number;
}

/** Where the plan is seen from: numbers only, so that it can be kept when the plan is read again. */
export interface View {
  readonly x: number;
  readonly y: number;
  readonly scale: number;
  /** The plan's size: a view of another size is not this plan's any more. */
  readonly width: number;
  readonly height: number;
}

export interface StageOptions {
  readonly pictures: Pictures;
  readonly rtl: boolean;
  /** The colour the theme gives a role. */
  readonly colour: (role: 'text' | 'muted' | 'accent' | 'surface') => string;
  /** The colour the theme gives a state. */
  readonly stateColour?: (state: string) => string;
  /** Asked for no motion: what would blink gets a thick outline instead. */
  readonly reducedMotion?: boolean;
  /** Told after the view moved. */
  readonly onView?: () => void;
  readonly onBroken: (id: string, cause: unknown) => void;
  /** The view to come back to. */
  readonly initial?: View | undefined;
}

export interface PlanStage {
  readonly konva: Konva.Stage;
  /** Draws the scene; the view stays unless the plan's size changed. */
  show(scene: Scene): void;
  /** Shows the live looks; only items whose look changed are drawn again. Returns how many changed. */
  apply(looks: ReadonlyMap<string, LiveLook>): number;
  /** Draws again with the colours of now. */
  redraw(): void;
  /** `undefined` until the plan was first placed. */
  view(): View | undefined;
  resize(width: number, height: number): void;
  /** Shows the whole plan. */
  fit(): void;
  /** Zooms keeping `at` (screen pixels, default the middle) where it is. */
  zoomBy(factor: number, at?: { x: number; y: number }): void;
  destroy(): void;
}

/** Konva takes a setting or none, never `undefined`. */
function set<T extends object>(config: T): { [K in keyof T]: Exclude<T[K], undefined> } {
  return Object.fromEntries(Object.entries(config).filter(([, v]) => v !== undefined)) as {
    [K in keyof T]: Exclude<T[K], undefined>;
  };
}

const minScale = 0.02;
const maxScale = 20;

/**
 * The Konva drawing of a plan (spec SYN §7.1): a thin adapter that draws what the draw list says. One element that
 * cannot be drawn becomes a placeholder and is reported; the others are drawn. Text is drawn on the canvas, never as
 * markup. Layout is the plan's in every language: only the writing direction of texts follows the language.
 */
export function createPlanStage(container: HTMLDivElement, options: StageOptions): PlanStage {
  const konva = new Konva.Stage({
    container,
    width: container.clientWidth,
    height: container.clientHeight,
    draggable: true,
  });
  const background = new Konva.Layer({ listening: false });
  const elements = new Konva.Layer();
  konva.add(background, elements);
  let scene: Scene | undefined;
  let drawn: { item: DrawItem; node: Konva.Group; label: Konva.Node | undefined }[] = [];
  let generation = 0;
  const tiles = new Map<string, Konva.Image>();
  const held = new Map<Konva.Image, () => void>();
  /** Whether the plan has its place on the screen: not while its place has no size (a hidden tab). */
  let placed = false;

  const paint = (value: Paint | undefined) =>
    value === undefined ? undefined : typeof value === 'string' ? value : options.colour(value.role);

  const pictureNode = (path: string, box: { x: number; y: number; width: number; height: number }, vector = false) => {
    const node = new Konva.Image({ ...box, image: undefined });
    const asked = generation;
    const picture = options.pictures.hold(path, vector);
    held.set(node, () => {
      picture.release();
    });
    void picture.image.then((image) => {
      if (asked === generation && image !== undefined) {
        node.image(image);
        node.getLayer()?.batchDraw();
      }
    });
    return node;
  };

  const shapeNodes = (shape: Shape): Konva.Shape[] => {
    switch (shape.draw) {
      case 'rect':
        return [
          new Konva.Rect(
            set({
              x: shape.x,
              y: shape.y,
              width: shape.w,
              height: shape.h,
              fill: paint(shape.fill),
              stroke: paint(shape.stroke),
              strokeWidth: shape.strokeWidth ?? 0,
              ...(shape.dashed === true ? { dash: [6, 4] } : {}),
            }),
          ),
        ];
      case 'ellipse':
        return [
          new Konva.Ellipse(
            set({
              x: shape.w / 2,
              y: shape.h / 2,
              radiusX: shape.w / 2,
              radiusY: shape.h / 2,
              fill: paint(shape.fill),
              stroke: paint(shape.stroke),
              strokeWidth: shape.strokeWidth ?? 0,
            }),
          ),
        ];
      case 'line': {
        const config = {
          points: shape.points.flat(),
          closed: shape.closed,
          stroke: paint(shape.stroke),
          strokeWidth: shape.strokeWidth ?? 0,
        };
        if (shape.arrow) {
          return [new Konva.Arrow(set({ ...config, fill: paint(shape.stroke) }))];
        }
        // The fill alone takes the opacity, so that the outline stays readable.
        const fill =
          shape.fill === undefined
            ? []
            : [
                new Konva.Line(
                  set({
                    points: config.points,
                    closed: true,
                    fill: paint(shape.fill),
                    opacity: shape.opacity ?? 1,
                  }),
                ),
              ];
        return [...fill, new Konva.Line(set(config))];
      }
      case 'sector':
        return [
          new Konva.Wedge(
            set({
              x: 0,
              y: 0,
              radius: shape.radius,
              angle: shape.angle,
              rotation: -shape.angle / 2,
              fill: paint(shape.fill),
              opacity: shape.opacity,
            }),
          ),
        ];
      case 'text': {
        const start = options.rtl ? 'right' : 'left';
        const end = options.rtl ? 'left' : 'right';
        const align = shape.align === 'center' ? 'center' : shape.align === 'start' ? start : end;
        return [
          new Konva.Text(
            set({
              x: shape.x,
              y: shape.y,
              ...(shape.width === undefined ? {} : { width: shape.width }),
              text: shape.text,
              fontSize: shape.size,
              fontStyle: shape.bold ? 'bold' : 'normal',
              align,
              direction: options.rtl ? 'rtl' : 'ltr',
              fill: paint(shape.fill),
            }),
          ),
        ];
      }
      case 'symbol': {
        const half = shape.size / 2;
        // Its state comes with the live data: until then it is drawn as unknown, never as normal.
        const unknown = [
          new Konva.Circle(
            set({
              radius: half,
              fill: paint({ role: 'surface' }),
              stroke: paint({ role: 'muted' }),
              strokeWidth: 2,
              dash: [4, 3],
            }),
          ),
          new Konva.Text(
            set({
              x: -half,
              y: -half / 2,
              width: shape.size,
              align: 'center',
              text: '?',
              fontSize: half,
              fill: paint({ role: 'muted' }),
            }),
          ),
        ];
        unknown.forEach((part: Konva.Shape) => {
          part.setAttr('placeholder', true);
        });
        return shape.symbol === undefined
          ? unknown
          : [
              ...unknown,
              pictureNode(
                symbolPath(shape.symbol, 'unknown'),
                { x: -half, y: -half, width: shape.size, height: shape.size },
                true,
              ),
            ];
      }
      case 'picture':
        return [pictureNode(filePath(shape.file), { x: 0, y: 0, width: shape.w, height: shape.h })];
    }
  };

  /** Thousands of shapes: none needs the second canvas of a perfect draw, or a shadow for its outline. */
  const lighten = (shape: Konva.Shape) => {
    shape.perfectDrawEnabled(false);
    shape.shadowForStrokeEnabled(false);
    // Nothing is picked by its shape, so no second drawing for the pointer. The part that brings the click on a device
    // (T6.02, interaction) turns picking on again for one invisible hit area per symbol.
    shape.listening(false);
  };

  const itemNode = (item: DrawItem) => {
    const { x, y, rotation, scale } = item.placement;
    const node = new Konva.Group({ id: item.id, x, y, rotation, scaleX: scale, scaleY: scale });
    let label: Konva.Node | undefined;
    try {
      node.add(...item.shapes.flatMap(shapeNodes));
      node.getChildren().forEach((child) => {
        lighten(child as Konva.Shape);
      });
      if (item.labelShape !== undefined) {
        [label] = shapeNodes(item.labelShape);
        if (label !== undefined) {
          node.add(label as Konva.Shape);
        }
      }
    } catch (cause) {
      options.onBroken(item.id, cause);
      node.destroyChildren();
      node.add(
        new Konva.Rect(set({ width: 32, height: 32, stroke: paint({ role: 'muted' }), strokeWidth: 2, dash: [6, 4] })),
        new Konva.Text(
          set({ width: 32, y: 8, align: 'center', text: '!', fontSize: 18, fill: paint({ role: 'muted' }) }),
        ),
      );
    }
    return { item, node, label };
  };

  const releaseAll = () => {
    held.forEach((release) => {
      release();
    });
    held.clear();
  };

  /** The part of the plan on the screen, in plan units. */
  const seenNow = () => {
    const scale = konva.scaleX();
    return {
      left: -konva.x() / scale,
      top: -konva.y() / scale,
      right: (konva.width() - konva.x()) / scale,
      bottom: (konva.height() - konva.y()) / scale,
      scale,
    };
  };

  const loadTiles = (of: Scene, from: Extract<Background, { kind: 'tiles' }>) => {
    const { pyramid, file } = from;
    const sx = of.width / pyramid.width;
    const sy = of.height / pyramid.height;
    const seen = seenNow();
    const level = levelFor(pyramid, seen.scale * sx * window.devicePixelRatio);
    const rect = { left: seen.left / sx, top: seen.top / sy, right: seen.right / sx, bottom: seen.bottom / sy };
    // The one tile of the whole picture stays underneath, so that nothing is blank while the finer ones load.
    const wanted = [...tilesIn(pyramid, 0, rect), ...(level === 0 ? [] : tilesIn(pyramid, level, rect))];
    const keys = new Set(wanted.map((t) => `${String(t.z)}/${String(t.x)}/${String(t.y)}`));
    for (const [key, node] of tiles) {
      if (!keys.has(key)) {
        held.get(node)?.();
        held.delete(node);
        node.destroy();
        tiles.delete(key);
      }
    }
    for (const tile of wanted) {
      const key = `${String(tile.z)}/${String(tile.x)}/${String(tile.y)}`;
      if (!tiles.has(key)) {
        const node = pictureNode(tilePath(file, tile.z, tile.x, tile.y), {
          x: tile.left * sx,
          y: tile.top * sy,
          width: tile.width * sx,
          height: tile.height * sy,
        });
        node.opacity(from.opacity);
        tiles.set(key, node);
        background.add(node);
        if (tile.z === 0) {
          node.moveToBottom();
        }
      }
    }
    background.batchDraw();
  };

  /** Within its zoom range and level of detail, and not hidden by its rules. */
  const isShown = (item: DrawItem, look: LiveLook | undefined) => {
    const scale = konva.scaleX();
    return (
      look?.visible !== false &&
      scale >= item.minZoom &&
      scale <= item.maxZoom &&
      (item.type !== 'device' || scale >= (scene?.symbolsFrom ?? 0))
    );
  };

  /** Zoom ranges and levels of detail, and the tiles of what is now seen. */
  const viewed = () => {
    if (scene === undefined) {
      return;
    }
    const scale = konva.scaleX();
    for (const { item, node, label } of drawn) {
      node.visible(isShown(item, looks.get(item.id)));
      label?.visible(scale >= scene.labelsFrom);
    }
    if (scene.background?.kind === 'tiles') {
      loadTiles(scene, scene.background);
    }
    konva.batchDraw();
    options.onView?.();
  };

  const fit = () => {
    if (scene === undefined || konva.width() === 0 || konva.height() === 0) {
      return;
    }
    const scale = Math.min(konva.width() / scene.width, konva.height() / scene.height);
    konva.scale({ x: scale, y: scale });
    konva.position({ x: (konva.width() - scene.width * scale) / 2, y: (konva.height() - scene.height * scale) / 2 });
    placed = true;
    viewed();
  };

  /** The first placing: where it was seen from before, else the whole plan. Waits for a size. */
  const place = () => {
    const back = options.initial;
    if (scene === undefined || konva.width() === 0 || konva.height() === 0) {
      return;
    }
    if (back?.width !== scene.width || back.height !== scene.height) {
      fit();
      return;
    }
    konva.scale({ x: back.scale, y: back.scale });
    konva.position({ x: back.x, y: back.y });
    placed = true;
    viewed();
  };

  const draw = () => {
    if (scene === undefined) {
      return;
    }
    generation += 1;
    releaseAll();
    background.destroyChildren();
    elements.destroyChildren();
    tiles.clear();
    [...shown.keys()].forEach(clear);
    blinking.clear();
    drawn = scene.items.map(itemNode);
    elements.add(...drawn.map((d) => d.node));
    apply(looks);
    if (scene.background?.kind === 'picture') {
      const { file, vector, opacity } = scene.background;
      const node = pictureNode(filePath(file), { x: 0, y: 0, width: scene.width, height: scene.height }, vector);
      node.opacity(opacity);
      background.add(node);
    }
    if (placed) {
      viewed();
    } else {
      place();
    }
  };

  /** What an item shows now, and what was added to show it. */
  interface Dressed {
    added: Konva.Node[];
    release: (() => void) | undefined;
    /** Puts back what the look changed of the item's own drawing. */
    restore: (() => void) | undefined;
  }
  const shown = new Map<string, Dressed & { key: string }>();
  const blinking = new Set<Konva.Group>();
  let looks: ReadonlyMap<string, LiveLook> = new Map();
  // One animation for everything that blinks: 1 Hz, between full and faint.
  const blink = new Konva.Animation((frame) => {
    const faint = Math.floor((frame?.time ?? 0) / 500) % 2 === 1;
    blinking.forEach((node) => node.opacity(faint ? 0.3 : 1));
  }, elements);

  const clear = (id: string) => {
    const was = shown.get(id);
    was?.restore?.();
    was?.added.forEach((node) => node.destroy());
    was?.release?.();
    shown.delete(id);
  };

  const dress = (item: DrawItem, node: Konva.Group, look: LiveLook) => {
    const colour = options.stateColour?.(look.state) ?? options.colour('muted');
    const painted = (value: string | undefined) => (value === 'state' ? colour : value);
    const added: Konva.Node[] = [];
    let release: (() => void) | undefined;
    const restores: (() => void)[] = [];
    const still = look.blink && options.reducedMotion === true;
    const symbol = item.shapes.find((s) => s.draw === 'symbol');
    if (symbol !== undefined) {
      const half = symbol.size / 2;
      // The placeholder is not drawn under a symbol, once the symbol's picture is there.
      const placeholder = node.getChildren().filter((child: Konva.Node) => child.getAttr('placeholder') === true);
      restores.push(() => {
        placeholder.forEach((child) => child.visible(true));
      });
      added.push(
        new Konva.Circle({
          radius: half + 3,
          stroke: painted(look.stroke) ?? colour,
          strokeWidth: still ? 6 : 3,
          ...(look.state === 'unknown' ? { dash: [4, 3] } : {}),
        }),
      );
      if (look.symbol !== undefined) {
        const picture = options.pictures.hold(symbolPath(look.symbol, look.state), true);
        release = picture.release;
        const image = new Konva.Image({
          x: -half,
          y: -half,
          width: symbol.size,
          height: symbol.size,
          image: undefined,
        });
        const asked = generation;
        void picture.image.then((found) => {
          if (asked === generation && found !== undefined && image.getParent() !== null) {
            image.image(found);
            placeholder.forEach((child) => child.visible(false));
            elements.batchDraw();
          }
        });
        added.push(image);
      }
    } else if (item.type === 'zone' && item.shapes[0]?.draw === 'line') {
      const points = item.shapes[0].points.flat();
      added.push(
        new Konva.Line(
          set({
            points,
            closed: true,
            fill: painted(look.fill) ?? (look.state === 'unknown' ? undefined : colour),
            opacity: 0.3,
          }),
        ),
      );
      added.push(
        new Konva.Line(
          set({
            points,
            closed: true,
            stroke: painted(look.stroke) ?? colour,
            strokeWidth: still ? 6 : 2,
            ...(look.state === 'unknown' ? { dash: [6, 4] } : {}),
          }),
        ),
      );
    } else {
      const own = node.getChildren()[0];
      if (own instanceof Konva.Shape) {
        const before = {
          fill: own.getAttr('fill') as unknown,
          stroke: own.getAttr('stroke') as unknown,
          dash: own.getAttr('dash') as unknown,
        };
        restores.push(() => {
          own.setAttrs(before as Konva.ShapeConfig);
        });
        const fill = painted(look.fill);
        const stroke = painted(look.stroke);
        if (fill !== undefined) {
          own.fill(fill);
        }
        if (stroke !== undefined) {
          own.stroke(stroke);
        }
        // Without a current reading the box is dashed: seen without colour.
        if (look.noReading) {
          own.setAttr('dash', [4, 3]);
        }
      }
    }
    if (look.text !== undefined && look.text !== '') {
      if (item.value === undefined) {
        const [first] = item.shapes;
        const at = first?.draw === 'line' ? first.points[0] : undefined;
        added.push(
          new Konva.Text({ x: (at?.[0] ?? 0) + 4, y: (at?.[1] ?? 0) + 4, text: look.text, fontSize: 16, fill: colour }),
        );
      } else {
        const reading = node.findOne<Konva.Text>('Text');
        if (reading !== undefined) {
          const before = reading.text();
          restores.push(() => {
            reading.text(before);
          });
          reading.text(look.text);
        }
      }
    }
    const [frame] = item.shapes;
    if (look.trend !== undefined && frame?.draw === 'rect') {
      // Under the reading; a gap stays a gap, a value on its own is a dot.
      const at = ([x, y]: readonly [number, number]) => [4 + x * (frame.w - 8), frame.h - 3 - y * (frame.h - 22)];
      for (const run of look.trend) {
        const points = run.flatMap(at);
        added.push(
          run.length > 1
            ? new Konva.Line({ points, stroke: colour, strokeWidth: 1.5 })
            : new Konva.Circle({ x: points[0] ?? 0, y: points[1] ?? 0, radius: 1.5, fill: colour }),
        );
      }
    }
    if (look.badge !== undefined) {
      added.push(new Konva.Text(set({ x: 12, y: -24, text: look.badge, fontSize: 12, fill: options.colour('text') })));
    }
    added.forEach((child) => {
      lighten(child as Konva.Shape);
      node.add(child as Konva.Shape);
    });
    const restore = () => {
      restores.forEach((undo) => {
        undo();
      });
    };
    return { added, release, restore };
  };

  const apply = (next: ReadonlyMap<string, LiveLook>) => {
    looks = next;
    let changed = 0;
    for (const { item, node } of drawn) {
      const look = next.get(item.id);
      const key = look === undefined ? '' : JSON.stringify(look);
      if ((shown.get(item.id)?.key ?? '') === key) {
        continue;
      }
      changed += 1;
      clear(item.id);
      blinking.delete(node);
      node.opacity(1);
      // Only what changed: the zoom range is unchanged, the look may hide or show the item.
      // Only what changed: the view did not move, the look may hide or show the item.
      node.visible(isShown(item, look));
      if (look !== undefined) {
        try {
          shown.set(item.id, { key, ...dress(item, node, look) });
        } catch (cause) {
          options.onBroken(item.id, cause);
          shown.set(item.id, { key, added: [], release: undefined, restore: undefined });
        }
        if (look.blink && options.reducedMotion !== true) {
          blinking.add(node);
        }
      }
    }
    if (blinking.size > 0 && !blink.isRunning()) {
      blink.start();
    } else if (blinking.size === 0 && blink.isRunning()) {
      blink.stop();
    }
    if (changed > 0) {
      elements.batchDraw();
    }
    return changed;
  };

  const zoomBy = (by: number, at = { x: konva.width() / 2, y: konva.height() / 2 }) => {
    const before = konva.scaleX();
    const scale = Math.min(maxScale, Math.max(minScale, before * by));
    konva.position({
      x: at.x - ((at.x - konva.x()) / before) * scale,
      y: at.y - ((at.y - konva.y()) / before) * scale,
    });
    konva.scale({ x: scale, y: scale });
    viewed();
  };

  konva.on('wheel', (e) => {
    e.evt.preventDefault();
    zoomBy(e.evt.deltaY < 0 ? 1.1 : 1 / 1.1, konva.getPointerPosition() ?? undefined);
  });
  konva.on('dragend', viewed);

  return {
    konva,
    show(next) {
      placed = placed && scene?.width === next.width && scene.height === next.height;
      scene = next;
      draw();
    },
    redraw: draw,
    apply,
    view() {
      return scene === undefined || !placed
        ? undefined
        : { x: konva.x(), y: konva.y(), scale: konva.scaleX(), width: scene.width, height: scene.height };
    },
    resize(width, height) {
      konva.size({ width, height });
      if (placed) {
        viewed();
      } else {
        place();
      }
    },
    fit,
    zoomBy,
    destroy() {
      generation += 1;
      blink.stop();
      [...shown.keys()].forEach(clear);
      releaseAll();
      konva.destroy();
    },
  };
}
