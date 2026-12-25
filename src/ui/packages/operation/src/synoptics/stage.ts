import Konva from 'konva';
import type { DrawItem, Paint, Shape } from './drawList.ts';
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
  readonly onBroken: (id: string, cause: unknown) => void;
  /** The view to come back to. */
  readonly initial?: View | undefined;
}

export interface PlanStage {
  readonly konva: Konva.Stage;
  /** Draws the scene; the view stays unless the plan's size changed. */
  show(scene: Scene): void;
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

  const itemNode = (item: DrawItem) => {
    const { x, y, rotation, scale } = item.placement;
    const node = new Konva.Group({ id: item.id, x, y, rotation, scaleX: scale, scaleY: scale });
    let label: Konva.Node | undefined;
    try {
      node.add(...item.shapes.flatMap(shapeNodes));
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

  /** Zoom ranges and levels of detail, and the tiles of what is now seen. */
  const viewed = () => {
    if (scene === undefined) {
      return;
    }
    const scale = konva.scaleX();
    for (const { item, node, label } of drawn) {
      const symbol = item.type === 'device';
      node.visible(scale >= item.minZoom && scale <= item.maxZoom && (!symbol || scale >= scene.symbolsFrom));
      label?.visible(scale >= scene.labelsFrom);
    }
    if (scene.background?.kind === 'tiles') {
      loadTiles(scene, scene.background);
    }
    konva.batchDraw();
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
    drawn = scene.items.map(itemNode);
    elements.add(...drawn.map((d) => d.node));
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
      releaseAll();
      konva.destroy();
    },
  };
}
