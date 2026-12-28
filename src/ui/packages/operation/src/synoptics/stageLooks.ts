import { iconPath, isIcon } from './icons.ts';
import Konva from 'konva';
import type { DrawItem } from './drawList.ts';
import { lighten, set } from './konvaKit.ts';
import type { LiveLook } from './looks.ts';
import type { PictureNodes } from './pictureNodes.ts';
import { symbolPath } from './pictures.ts';
import type { StageOptions } from './stage.ts';

interface Deps {
  readonly options: StageOptions;
  readonly pictures: PictureNodes;
  readonly elements: Konva.Layer;
  /** The items on the canvas now. */
  readonly drawn: () => readonly {
    readonly item: DrawItem;
    readonly node: Konva.Group;
    readonly hit?: Konva.Group | undefined;
  }[];
  readonly isShown: (item: DrawItem, look: LiveLook | undefined) => boolean;
  /** Pixels on the screen for a unit of the plan. */
  readonly scale: () => number;
}

/**
 * What is not in order is told by a sign at the symbol, as in the lists beside the plan: the forms of the symbols
 * and the icons of the rules do not tell alarm from fault. What is not known has its dashed ring.
 */
const signs: Partial<Record<LiveLook['state'], string>> = {
  alarm: 'circle-alert',
  fault: 'triangle-alert',
  warning: 'info',
  maintenance: 'wrench',
  disabled: 'ban',
  offline: 'power-off',
};
/** How large a sign is on the screen at least, in pixels, however far the plan is seen from; never larger than its symbol. */
const leastSign = 14;

/** What the live data adds to the drawing of the items. */
export function createStageLooks({ options, pictures, elements, drawn, isShown, scale }: Deps) {
  const direction = options.rtl ? 'rtl' : 'ltr';
  /** The signs now drawn, each with its size and that of its symbol. */
  const signsNow = new Map<Konva.Group, { size: number; most: number }>();
  let sizedFor = scale();
  const sizeSign = (sign: Konva.Group, { size, most }: { size: number; most: number }) => {
    const by = Math.max(1, Math.min(leastSign / scale(), most) / size);
    sign.scale({ x: by, y: by });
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
    const releases: (() => void)[] = [];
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
      const current = pictures.drawing();
      const picture = (path: string, side: number, then?: () => void) => {
        const held = pictures.hold(path, true);
        releases.push(held.release);
        const image = new Konva.Image({ x: -side / 2, y: -side / 2, width: side, height: side, image: undefined });
        void held.image.then((found) => {
          if (current() && found !== undefined && image.getParent() !== null) {
            image.image(found);
            then?.();
            elements.batchDraw();
          }
        });
        return image;
      };
      // The icon of a rule goes before the symbol; one that is not known does not take it away.
      const path = isIcon(look.icon)
        ? iconPath(look.icon, colour)
        : look.symbol === undefined
          ? undefined
          : symbolPath(look.symbol, look.state);
      if (path !== undefined) {
        const image = picture(path, symbol.size, () => {
          placeholder.forEach((child) => child.visible(false));
        });
        added.push(image);
      }
      const name = signs[look.state];
      if (name !== undefined) {
        // On the ring, opposite to the badge of a rule.
        const size = Math.max(12, symbol.size * 0.4);
        const at = -(half + 3) * Math.SQRT1_2;
        const sign = new Konva.Group({ x: at, y: at, name: 'sign', listening: false });
        const corner = -size / 2 - 1;
        const under = { x: corner, y: corner, width: size + 2, height: size + 2, cornerRadius: size / 2 + 1 };
        const parts = [
          new Konva.Rect({ ...under, fill: options.colour('surface') }),
          picture(iconPath(name, colour), size),
        ];
        parts.forEach(lighten);
        sign.add(...parts);
        const sizes = { size, most: symbol.size };
        signsNow.set(sign, sizes);
        releases.push(() => signsNow.delete(sign));
        sizeSign(sign, sizes);
        added.push(sign);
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
          new Konva.Text({
            x: (at?.[0] ?? 0) + 4,
            y: (at?.[1] ?? 0) + 4,
            text: look.text,
            fontSize: 16,
            fill: colour,
            direction,
          }),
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
    if (item.range !== undefined && frame?.draw === 'rect') {
      // The whole way, and over it what is reached.
      const way = { fill: options.colour('muted'), opacity: 0.3 };
      const reached = { fill: look.level?.colour ?? options.colour('accent') };
      const part = look.level?.part ?? 0;
      if (item.type === 'bar') {
        const at = { x: 4, y: 20, height: Math.max(4, frame.h - 24) };
        added.push(new Konva.Rect({ ...at, width: frame.w - 8, ...way }));
        if (part > 0) {
          added.push(new Konva.Rect({ ...at, width: part * (frame.w - 8), ...reached }));
        }
      } else {
        const radius = Math.max(4, Math.min(frame.w / 2, frame.h) - 4);
        const at = { x: frame.w / 2, y: frame.h - 4, innerRadius: radius * 0.7, outerRadius: radius, rotation: 180 };
        added.push(new Konva.Arc({ ...at, angle: 180, ...way }));
        if (part > 0) {
          added.push(new Konva.Arc({ ...at, angle: part * 180, ...reached }));
        }
      }
    }
    if (look.badge !== undefined) {
      added.push(
        new Konva.Text(set({ x: 12, y: -24, text: look.badge, fontSize: 12, fill: options.colour('text'), direction })),
      );
    }
    added.forEach((child) => {
      if (child instanceof Konva.Shape) {
        lighten(child);
      }
      node.add(child as Konva.Shape);
    });
    const restore = () => {
      restores.forEach((undo) => {
        undo();
      });
    };
    const release = () => {
      releases.forEach((free) => {
        free();
      });
    };
    return { added, release, restore };
  };

  const apply = (next: ReadonlyMap<string, LiveLook>) => {
    looks = next;
    let changed = 0;
    for (const { item, node, hit } of drawn()) {
      const look = next.get(item.id);
      const key = look === undefined ? '' : JSON.stringify(look);
      if ((shown.get(item.id)?.key ?? '') === key) {
        continue;
      }
      changed += 1;
      clear(item.id);
      blinking.delete(node);
      node.opacity(1);
      // Only what changed: the view did not move, the look may hide or show the item.
      node.visible(isShown(item, look));
      if (hit !== undefined && hit.visible() !== node.visible()) {
        hit.visible(node.visible());
        hit.getLayer()?.batchDraw();
      }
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

  return {
    apply,
    of: (id: string) => looks.get(id),
    /** After the view moved: seen from nearer or farther, the signs have another size. */
    viewed() {
      if (scale() !== sizedFor) {
        sizedFor = scale();
        signsNow.forEach((sizes, sign) => {
          sizeSign(sign, sizes);
        });
      }
    },
    /** For items drawn anew: what was added to the old ones goes. */
    clear() {
      [...shown.keys()].forEach(clear);
      blinking.clear();
    },
    /** For some items drawn anew, while their old drawings are still there. */
    forget(ids: ReadonlySet<string>) {
      for (const { item, node } of drawn()) {
        if (ids.has(item.id)) {
          clear(item.id);
          blinking.delete(node);
        }
      }
    },
    /** Shows the looks of before on the items drawn anew. */
    again: () => apply(looks),
    stop() {
      blink.stop();
      [...shown.keys()].forEach(clear);
    },
  };
}
