import Konva from 'konva';
import { stepOf, ticksOf, type Aids, type Guide, type Grid } from './snapping.ts';

/** How wide the rulers are, in screen pixels. */
export const rulerSize = 18;
/** Closer than this the lines of the grid are not told apart: only every fifth, tenth… is drawn. */
const gridApart = 8;

interface Colours {
  readonly colour: (role: 'text' | 'muted' | 'accent' | 'surface') => string;
}

/** The part of the plan on the screen. */
const seenBy = (stage: Konva.Stage) => {
  const scale = stage.scaleX();
  return {
    scale,
    left: -stage.x() / scale,
    top: -stage.y() / scale,
    right: (stage.width() - stage.x()) / scale,
    bottom: (stage.height() - stage.y()) / scale,
  };
};

/** The grid under the elements: one shape, whatever the number of its lines. */
export function createGrid(layer: Konva.Layer, options: Colours) {
  let grid: Grid | undefined;
  let size = { width: 0, height: 0 };
  const shape = new Konva.Shape({
    sceneFunc(context) {
      const stage = layer.getStage();
      if (stage === null || grid === undefined) {
        return;
      }
      const seen = seenBy(stage);
      const every = { x: stepOf(grid, 'x') ?? 0, y: stepOf(grid, 'y') ?? 0 };
      for (const axis of ['x', 'y'] as const) {
        while (every[axis] > 0 && every[axis] * seen.scale < gridApart) {
          every[axis] *= 5;
        }
      }
      const { width, height } = size;
      context.beginPath();
      for (
        let x = Math.max(0, Math.ceil(seen.left / every.x) * every.x);
        x <= Math.min(width, seen.right);
        x += every.x
      ) {
        context.moveTo(x, Math.max(0, seen.top));
        context.lineTo(x, Math.min(height, seen.bottom));
      }
      for (
        let y = Math.max(0, Math.ceil(seen.top / every.y) * every.y);
        y <= Math.min(height, seen.bottom);
        y += every.y
      ) {
        context.moveTo(Math.max(0, seen.left), y);
        context.lineTo(Math.min(width, seen.right), y);
      }
      context.setAttr('strokeStyle', options.colour('muted'));
      context.setAttr('globalAlpha', 0.35);
      context.setAttr('lineWidth', 1 / seen.scale);
      context.stroke();
    },
  });
  layer.add(shape);
  return {
    show(aids: Aids | undefined, of: { width: number; height: number }) {
      grid = aids?.grid;
      size = of;
      layer.batchDraw();
    },
  };
}

/** The rulers at the upper and left side, in units of the plan, and the guides of what is moved. */
export function createRulers(layer: Konva.Layer, options: Colours) {
  const guides = new Konva.Group();
  let shown = false;
  const shape = new Konva.Shape({
    sceneFunc(context) {
      const stage = layer.getStage();
      if (stage === null || !shown) {
        return;
      }
      const seen = seenBy(stage);
      // In pixels of the screen from here on: the plan is zoomed under the rulers, not they.
      context.save();
      context.translate(seen.left, seen.top);
      context.scale(1 / seen.scale, 1 / seen.scale);
      context.setAttr('fillStyle', options.colour('surface'));
      context.fillRect(0, 0, stage.width(), rulerSize);
      context.fillRect(0, 0, rulerSize, stage.height());
      context.setAttr('strokeStyle', options.colour('muted'));
      context.setAttr('fillStyle', options.colour('text'));
      context.setAttr('lineWidth', 1);
      context.setAttr('font', '10px sans-serif');
      context.setAttr('direction', 'ltr');
      context.beginPath();
      for (const tick of ticksOf(seen.left, seen.right, seen.scale)) {
        const x = (tick - seen.left) * seen.scale;
        if (x > rulerSize) {
          context.moveTo(x, rulerSize - 6);
          context.lineTo(x, rulerSize);
          context.fillText(String(tick), x + 2, 10);
        }
      }
      for (const tick of ticksOf(seen.top, seen.bottom, seen.scale)) {
        const y = (tick - seen.top) * seen.scale;
        if (y > rulerSize) {
          context.moveTo(rulerSize - 6, y);
          context.lineTo(rulerSize, y);
          // Upwards along the ruler: a long number has no room across it.
          context.save();
          context.translate(10, y - 2);
          context.rotate(-Math.PI / 2);
          context.fillText(String(tick), 0, 0);
          context.restore();
        }
      }
      context.stroke();
      context.restore();
    },
  });
  layer.add(guides, shape);
  return {
    show(on: boolean) {
      shown = on;
    },
    guide(lines: readonly Guide[]) {
      if (lines.length === 0 && guides.children.length === 0) {
        return;
      }
      guides.destroyChildren();
      for (const { axis, at, from, to } of lines) {
        guides.add(
          new Konva.Line({
            name: 'guide',
            points: axis === 'x' ? [at, from, at, to] : [from, at, to, at],
            stroke: options.colour('accent'),
            strokeWidth: 1,
            strokeScaleEnabled: false,
            dash: [4, 3],
          }),
        );
      }
      layer.batchDraw();
    },
  };
}
