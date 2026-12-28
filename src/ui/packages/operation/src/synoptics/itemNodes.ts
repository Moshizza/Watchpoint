import Konva from 'konva';
import type { DrawItem, Paint, Shape } from './drawList.ts';
import { iconPath } from './icons.ts';
import { lighten, set } from './konvaKit.ts';
import type { PictureNodes } from './pictureNodes.ts';
import { filePath, symbolPath } from './pictures.ts';
import type { StageOptions } from './stage.ts';

/** The Konva nodes of the items of the draw list. */
export function createItemNodes(options: StageOptions, pictures: PictureNodes) {
  const paint = (value: Paint | undefined) =>
    value === undefined ? undefined : typeof value === 'string' ? value : options.colour(value.role);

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
              rotation: shape.turn - shape.angle / 2,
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
              direction: options.rtl ? 'rtl' : 'ltr',
              fill: paint({ role: 'muted' }),
            }),
          ),
        ];
        unknown.forEach((part: Konva.Shape) => {
          part.setAttr('placeholder', true);
        });
        if (shape.symbol === undefined) {
          return unknown;
        }
        const at = { x: -half, y: -half, width: shape.size, height: shape.size };
        const picture = pictures.node(symbolPath(shape.symbol, 'unknown'), at, true);
        // It goes too once the live data has its own: the icon of a rule does not cover it.
        picture.setAttr('placeholder', true);
        return [...unknown, picture];
      }
      case 'icon':
        return [
          pictures.node(
            iconPath(shape.icon, paint(shape.fill) ?? ''),
            { x: 0, y: 0, width: shape.w, height: shape.h },
            true,
          ),
        ];
      case 'picture':
        return [pictures.node(filePath(shape.file), { x: 0, y: 0, width: shape.w, height: shape.h })];
    }
  };

  /** One invisible shape that is picked, instead of every shape of the drawing. */
  const hitArea = (item: DrawItem) => {
    const { x, y, rotation, scale } = item.placement;
    const node = new Konva.Group({ x, y, rotation, scaleX: scale, scaleY: scale, name: `hit-${item.id}` });
    const [first] = item.shapes;
    const clear = 'rgba(0,0,0,0)';
    const area =
      first?.draw === 'symbol'
        ? new Konva.Circle({ radius: first.size / 2 + 3, fill: clear })
        : first?.draw === 'line'
          ? new Konva.Line({ points: first.points.flat(), closed: true, fill: clear })
          : new Konva.Rect(
              first?.draw === 'rect' || first?.draw === 'text'
                ? set({
                    x: first.x,
                    y: first.y,
                    width: first.draw === 'rect' ? first.w : (first.width ?? 100),
                    height: first.draw === 'rect' ? first.h : first.size * 1.4,
                    fill: clear,
                  })
                : { width: 32, height: 32, fill: clear },
            );
    area.name('hit');
    node.add(area);
    node.on('click tap', (event) => {
      // Not the other mouse buttons: the right one is the context menu's.
      if (!('button' in event.evt) || event.evt.button === 0) {
        options.onActivate?.(item, false);
      }
    });
    node.on('dblclick dbltap', () => {
      options.onActivate?.(item, true);
    });
    node.on('mouseenter', () => {
      const stage = node.getStage();
      if (stage !== null) {
        stage.container().style.cursor = 'pointer';
      }
    });
    node.on('mouseleave', () => {
      const stage = node.getStage();
      if (stage !== null) {
        stage.container().style.cursor = '';
      }
    });
    return node;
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
    return { item, node, label, hit: item.action === undefined ? undefined : hitArea(item) };
  };

  return itemNode;
}
