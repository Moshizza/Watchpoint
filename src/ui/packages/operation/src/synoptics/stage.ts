import Konva from 'konva';
import type { DrawItem } from './drawList.ts';
import { createGestures } from './gestures.ts';
import { groundOf } from './ground.ts';
import { createItemNodes } from './itemNodes.ts';
import type { LiveLook } from './looks.ts';
import { createPictureNodes } from './pictureNodes.ts';
import { filePath, type Pictures } from './pictures.ts';
import { createStageLooks } from './stageLooks.ts';
import { createTileLayer } from './tileLayer.ts';
import type { Pyramid } from './tiles.ts';

export type Background = {
  readonly file: string;
  readonly opacity: number;
  /** On a white sheet, in every theme. */
  readonly light?: boolean;
} & ({ readonly kind: 'tiles'; readonly pyramid: Pyramid } | { readonly kind: 'picture'; readonly vector: boolean });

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
  /** Told before a plan is drawn: whether it lies on a white sheet, so that the colours are those that go with one. */
  readonly onWhite?: (white: boolean) => void;
  /** Asked for no motion: what would blink gets a thick outline instead. */
  readonly reducedMotion?: boolean;
  /** A click or tap on an element that does something; a double one on a device. */
  readonly onActivate?: (item: DrawItem, double: boolean) => void;
  /** A right click or long press on a device: where on the drawing, in screen pixels. */
  readonly onMenu?: (item: DrawItem, at: { x: number; y: number }) => void;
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
  panBy(dx: number, dy: number): void;
  /** Centres an item, close enough to read its label, and lets it pulse. */
  reveal(id: string, zoom?: number): void;
  /** Tells of every move of the view, a drag as it goes; returns how to stop. */
  follow(listener: (view: View | undefined) => void): () => void;
  destroy(): void;
}

const minScale = 0.02;
const maxScale = 20;
const pulseMs = 5_000;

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
  const elements = new Konva.Layer({ listening: false });
  // What is picked has its own layer: states change many times a second and must not redraw what picks.
  const hits = new Konva.Layer();
  konva.add(background, elements, hits);
  let scene: Scene | undefined;
  let drawn: { item: DrawItem; node: Konva.Group; label: Konva.Node | undefined; hit: Konva.Group | undefined }[] = [];
  /** Whether the plan has its place on the screen: not while its place has no size (a hidden tab). */
  let placed = false;
  const pictures = createPictureNodes(options.pictures);
  const itemNode = createItemNodes(
    {
      ...options,
      // Made below; only called once somebody touches or clicks.
      onActivate: (item, double) => {
        if (!gestures.longPressed()) {
          options.onActivate?.(item, double);
        }
      },
    },
    pictures,
  );
  const tiles = createTileLayer(background, pictures);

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

  const looks = createStageLooks({
    options,
    pictures,
    elements,
    drawn: () => drawn,
    isShown,
    scale: () => konva.scaleX(),
  });

  /** Zoom ranges and levels of detail, and the tiles of what is now seen. */
  const followers = new Set<(view: View | undefined) => void>();
  const current = (): View | undefined =>
    scene === undefined || !placed
      ? undefined
      : { x: konva.x(), y: konva.y(), scale: konva.scaleX(), width: scene.width, height: scene.height };
  const tell = () => {
    followers.forEach((listener) => {
      listener(current());
    });
  };

  const viewed = () => {
    if (scene === undefined) {
      return;
    }
    const scale = konva.scaleX();
    for (const { item, node, label, hit } of drawn) {
      node.visible(isShown(item, looks.of(item.id)));
      hit?.visible(node.visible());
      label?.visible(scale >= scene.labelsFrom);
    }
    looks.viewed();
    if (scene.background?.kind === 'tiles') {
      tiles.load(scene, scene.background, seenNow());
    }
    konva.batchDraw();
    options.onView?.();
    tell();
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
    pictures.reset();
    background.destroyChildren();
    elements.destroyChildren();
    hits.destroyChildren();
    pulse?.stop();
    tiles.clear();
    looks.clear();
    drawn = scene.items.map(itemNode);
    elements.add(...drawn.map((d) => d.node));
    hits.add(...drawn.flatMap((d) => (d.hit === undefined ? [] : [d.hit])));
    looks.again();
    const ground = groundOf(scene.background, scene);
    if (ground !== undefined) {
      background.add(ground);
    }
    if (scene.background?.kind === 'picture') {
      const { file, vector, opacity } = scene.background;
      const node = pictures.node(filePath(file), { x: 0, y: 0, width: scene.width, height: scene.height }, vector);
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
  // What lies over the drawing moves with it; nothing else is worked out while the drag goes on.
  konva.on('dragmove', tell);

  const panBy = (dx: number, dy: number) => {
    konva.position({ x: konva.x() + dx, y: konva.y() + dy });
    viewed();
  };

  let pulse: { ring: Konva.Circle; stop: () => void } | undefined;
  const reveal = (id: string, zoom?: number) => {
    const found = drawn.find((d) => d.item.id === id);
    if (found === undefined || scene === undefined) {
      return;
    }
    const least = Math.max(scene.labelsFrom, found.item.minZoom);
    const scale = Math.min(maxScale, Math.max(zoom ?? konva.scaleX(), least));
    const box = found.node.getClientRect({ relativeTo: elements });
    const at = { x: box.x + box.width / 2, y: box.y + box.height / 2 };
    konva.scale({ x: scale, y: scale });
    konva.position({ x: konva.width() / 2 - at.x * scale, y: konva.height() / 2 - at.y * scale });
    viewed();
    pulse?.stop();
    const radius = Math.max(box.width, box.height) / 2 + 8;
    const ring = new Konva.Circle({
      ...at,
      radius,
      stroke: options.colour('accent'),
      strokeWidth: 4,
      listening: false,
    });
    elements.add(ring);
    // Asked for no motion: the ring stands still for as long.
    const beat =
      options.reducedMotion === true
        ? undefined
        : new Konva.Animation((frame) => {
            ring.opacity(0.4 + 0.6 * Math.abs(Math.cos(((frame?.time ?? 0) * Math.PI) / 1_000)));
          }, elements);
    beat?.start();
    const stop = () => {
      clearTimeout(timer);
      beat?.stop();
      ring.destroy();
      elements.batchDraw();
    };
    const timer = setTimeout(stop, pulseMs);
    pulse = { ring, stop };
    elements.batchDraw();
  };

  // Two fingers zoom; a finger held still asks for the menu of what is under it.
  const gestures = createGestures({
    zoomBy,
    drag: (allowed) => {
      konva.draggable(allowed);
      if (!allowed) {
        konva.stopDrag();
      }
    },
    hold: (at) => {
      const id = hits.getIntersection(at)?.getParent()?.name().slice('hit-'.length);
      const found = drawn.find((d) => d.item.id === id);
      if (found !== undefined) {
        konva.stopDrag();
        options.onMenu?.(found.item, at);
      }
    },
  });
  const touches = (event: TouchEvent) => {
    const origin = container.getBoundingClientRect();
    return [...event.touches].map((t) => ({ x: t.clientX - origin.left, y: t.clientY - origin.top }));
  };
  konva.on('touchstart', (e) => {
    gestures.start(touches(e.evt));
  });
  konva.on('touchmove', (e) => {
    e.evt.preventDefault();
    gestures.move(touches(e.evt));
  });
  konva.on('mousedown', () => {
    gestures.mouseDown();
  });
  konva.on('touchend', (e) => {
    gestures.end(touches(e.evt));
  });
  konva.on('contextmenu', (e) => {
    e.evt.preventDefault();
    const id = e.target.getParent()?.name().slice('hit-'.length);
    const found = drawn.find((d) => d.item.id === id);
    const at = konva.getPointerPosition();
    if (found !== undefined && at !== null) {
      options.onMenu?.(found.item, at);
    }
  });

  return {
    konva,
    show(next) {
      placed = placed && scene?.width === next.width && scene.height === next.height;
      scene = next;
      options.onWhite?.(next.background?.light === true);
      draw();
    },
    redraw: draw,
    apply: looks.apply,
    view: current,
    follow(listener) {
      followers.add(listener);
      listener(current());
      return () => {
        followers.delete(listener);
      };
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
    panBy,
    reveal,
    destroy() {
      pulse?.stop();
      gestures.end([]);
      looks.stop();
      pictures.reset();
      konva.destroy();
    },
  };
}
