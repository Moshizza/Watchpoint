import {
  boundsOf,
  createItemNodes,
  createPictureNodes,
  createStageLooks,
  createTileLayer,
  drawList,
  groundOf,
  filePath,
  ownBoundsOf,
  readPlan,
  type Background,
  type Box,
  type DrawItem,
  type DrawOptions,
  type LiveLook,
  type StageOptions,
} from '@watchpoint/operation/synoptics';
import Konva from 'konva';
import { centreOf, isUniform, moveBy, pull, rotateBy, scaleBy, type Handle } from './commands.ts';
import { cornersOn, moveCorner } from './corners.ts';
import { changeable, type PlanDocument } from './document.ts';
import { elementOf, evenly, isClosed, isComplete, mostCorners, samePlace, usual, wayOf, type Tool } from './drawing.ts';
import type { Command } from './history.ts';
import {
  drawnOf,
  elementIdOf,
  frameOf,
  handlesOf,
  onFrame,
  pick,
  unionOf,
  within,
  type At,
  type Drawn,
  type Frame,
} from './picking.ts';
import { snapperOf, type Aids, type Guide, type Snapper } from './snapping.ts';
import { createGrid, createRulers, rulerSize } from './stageAids.ts';

export interface EditorStageOptions extends Pick<
  StageOptions,
  'pictures' | 'rtl' | 'colour' | 'stateColour' | 'onWhite' | 'onBroken'
> {
  readonly words: DrawOptions;
  onSelect(ids: readonly string[]): void;
  onChange(label: string, command: Command): void;
  /** A tool was used: the points it was given, and how much of the plan one pixel shows there. */
  onDraw(tool: Tool, points: readonly At[], unit: number): void;
  /** Something is drawn that is not in the plan yet, or no longer. */
  onDrawing?(drawing: boolean): void;
  /** Told after zooming and moving the view. */
  onView?(): void;
}

export interface EditorScene {
  readonly document: PlanDocument;
  readonly background: Background | undefined;
  readonly selection: readonly string[];
  readonly readOnly: boolean;
  readonly aids?: Aids;
}

interface Node {
  readonly item: DrawItem;
  readonly node: Konva.Group;
  readonly label: Konva.Node | undefined;
}

/** What the pointer is doing. */
type Gesture =
  | { readonly kind: 'pan'; readonly from: At; readonly view: At }
  | { readonly kind: 'marquee'; readonly from: At; readonly add: readonly string[] }
  /** Dragged from its first point to the last one, or given corner by corner: then it stays while no button is down. */
  | {
      readonly kind: 'draw';
      readonly from: At;
      readonly tool: Tool;
      readonly points: readonly At[];
      /** Where the pointer was for the last corner. */
      readonly pressed: At | undefined;
    }
  | { readonly kind: 'move'; readonly from: At; readonly hit: string; readonly ids: readonly string[] }
  | {
      readonly kind: 'corner';
      readonly from: At;
      readonly index: number;
      /** Where the corner is, before it is moved. */
      readonly corner: At;
      readonly single: DrawItem;
      readonly ids: readonly string[];
    }
  | { readonly kind: 'rotate'; readonly from: At; readonly centre: At; readonly ids: readonly string[] }
  | {
      readonly kind: 'pull';
      readonly from: At;
      readonly handle: Handle;
      readonly frame: Frame;
      readonly single: DrawItem | undefined;
      readonly ids: readonly string[];
    };

/** What the keys held down say about a movement. */
interface Keys {
  readonly steps: boolean;
  readonly freely: boolean;
}
const keysOf = (event: PointerEvent): Keys => ({ steps: event.shiftKey, freely: event.ctrlKey || event.metaKey });

const minScale = 0.02;
const maxScale = 20;
/** In screen pixels. */
const handleSize = 9;
const turnerAway = 26;
const reachOfHandle = 9;
const reachOfElement = 4;
const snapWithin = 6;
/** An element with more corners has no handles for them: they would hide it. */
const cornersShown = 60;
/** A press that moves less than this is a click. */
const clickWithin = 3;
/** With more elements only the box around all of them is drawn. */
const outlined = 200;

/**
 * The drawing in the editor (spec SYN §9.1). It draws with the nodes of the viewer, so that a plan looks as it will, and
 * replaces only those of elements that changed. While something is moved it is on a layer of its own: the thousands of
 * others are not drawn again. The plan is changed once, when the pointer is let go.
 */
export function createEditorStage(container: HTMLDivElement, options: EditorStageOptions) {
  const konva = new Konva.Stage({ container, width: container.clientWidth, height: container.clientHeight });
  const background = new Konva.Layer({ listening: false });
  const lines = new Konva.Layer({ listening: false });
  const elements = new Konva.Layer({ listening: false });
  const moving = new Konva.Layer({ listening: false });
  const overlay = new Konva.Layer({ listening: false });
  konva.add(background, lines, elements, moving, overlay);
  const sheet = new Konva.Rect({ strokeWidth: 1, strokeScaleEnabled: false });
  const carried = new Konva.Group();
  moving.add(carried);
  const marks = new Konva.Group();
  const marquee = new Konva.Rect({ visible: false, strokeWidth: 1, strokeScaleEnabled: false, dash: [4, 3] });
  const grid = createGrid(lines, options);
  overlay.add(marks, marquee);
  const rulers = createRulers(overlay, options);

  const pictures = createPictureNodes(options.pictures);
  const itemNode = createItemNodes(options, pictures);
  const tiles = createTileLayer(background, pictures);
  let scene: EditorScene | undefined;
  let labelsFrom = 0;
  let nodes: Node[] = [];
  let drawn: Drawn[] = [];
  /** What reacts to the pointer: nothing that is locked, so that work goes on over it. */
  let touchable: Drawn[] = [];
  let gesture: Gesture | undefined;
  let moved = false;
  /** For the movement that goes on: the lines of what stays, and the box of what moves. */
  let snapping: { snapper: Snapper; box: Box | undefined } | undefined;
  let panning = false;
  let tool: Tool | undefined;
  let placed = false;
  let backgroundKey: string | undefined;
  // The editor hides nothing: an element that a rule hides must still be found and changed.
  const looks = createStageLooks({
    options,
    pictures,
    elements,
    drawn: () => nodes,
    isShown: () => true,
    scale: () => konva.scaleX(),
  });

  const toPlan = (at: At): At => ({
    x: (at.x - konva.x()) / konva.scaleX(),
    y: (at.y - konva.y()) / konva.scaleX(),
  });
  const reach = (pixels: number) => pixels / konva.scaleX();

  /** The outlines and handles of what is selected. */
  const mark = (frame = scene === undefined ? undefined : frameOf(drawn, scene.selection)) => {
    marks.destroyChildren();
    if (scene === undefined || frame === undefined) {
      overlay.batchDraw();
      return;
    }
    const stroke = options.colour('accent');
    const line = { stroke, strokeWidth: 1.5, strokeScaleEnabled: false };
    const chosen = new Set(scene.selection);
    if (frame.single === undefined && chosen.size <= outlined) {
      for (const { root, box } of drawn) {
        if (chosen.has(root)) {
          marks.add(new Konva.Rect({ ...line, strokeWidth: 1, x: box.left, y: box.top, ...sizeOf(box) }));
        }
      }
    }
    const { x, y, rotation, left, top } = frame.frame;
    marks.add(new Konva.Rect({ ...line, x, y, rotation, offsetX: -left, offsetY: -top, ...sizeOf(frame.frame) }));
    if (!scene.readOnly && changeable(scene.document, scene.selection).size > 0) {
      const side = reach(handleSize);
      const knob = { ...line, fill: options.colour('surface'), rotation };
      for (const handle of handles(frame)) {
        const at = onFrame(frame.frame, handle);
        marks.add(new Konva.Rect({ ...knob, ...at, width: side, height: side, offsetX: side / 2, offsetY: side / 2 }));
      }
      marks.add(new Konva.Circle({ ...knob, ...turner(frame.frame), radius: side / 2 }));
      // Over the handles of the sides: at the end of a line it is the end that is taken.
      for (const at of cornerHandles(frame.single)) {
        marks.add(new Konva.Circle({ ...knob, ...at, fill: stroke, radius: side / 2 }));
      }
    }
    overlay.batchDraw();
  };
  const handles = (frame: NonNullable<ReturnType<typeof frameOf>>) => {
    const element =
      frame.single === undefined ? undefined : scene?.document.elements.find((e) => e.id === frame.single?.id);
    return handlesOf(element === undefined || isUniform(element));
  };
  const cornerHandles = (single: DrawItem | undefined) => {
    const corners = cornersOn(scene?.document.elements.find((e) => e.id === single?.id));
    return corners.length > cornersShown ? [] : corners;
  };
  const turner = (frame: Frame) => onFrame(frame, { x: 0, y: -1 }, reach(turnerAway));

  const viewed = () => {
    if (scene === undefined) {
      return;
    }
    const shown = konva.scaleX() >= labelsFrom;
    nodes.forEach(({ label }) => label?.visible(shown));
    looks.viewed();
    if (scene.background?.kind === 'tiles') {
      const { x, y } = toPlan({ x: 0, y: 0 });
      const end = toPlan({ x: konva.width(), y: konva.height() });
      tiles.load(scene.document.canvas, scene.background, {
        left: x,
        top: y,
        right: end.x,
        bottom: end.y,
        scale: konva.scaleX(),
      });
    }
    mark();
    konva.batchDraw();
    options.onView?.();
  };
  const see = (scale: number, x: number, y: number) => {
    konva.scale({ x: scale, y: scale });
    konva.position({ x, y });
    placed = true;
    viewed();
  };
  const show = (box: Box, most = maxScale) => {
    const { width, height } = sizeOf(box);
    // Beside the rulers, not under them.
    const beside = scene?.aids === undefined ? 0 : rulerSize;
    const room = { width: konva.width() - beside, height: konva.height() - beside };
    if (room.width <= 0 || room.height <= 0 || scene === undefined) {
      return;
    }
    const scale = Math.max(minScale, Math.min(most, room.width / width, room.height / height));
    const { x, y } = centreOf(box);
    see(scale, beside + room.width / 2 - x * scale, beside + room.height / 2 - y * scale);
  };
  const fit = () => {
    if (scene !== undefined) {
      const { width, height } = scene.document.canvas;
      show({ left: 0, top: 0, right: width, bottom: height });
    }
  };
  const zoomBy = (factor: number, at: At = { x: konva.width() / 2, y: konva.height() / 2 }) => {
    const before = konva.scaleX();
    const scale = Math.min(maxScale, Math.max(minScale, before * factor));
    see(scale, at.x - ((at.x - konva.x()) / before) * scale, at.y - ((at.y - konva.y()) / before) * scale);
  };

  const discard = ({ node }: Node) => {
    node.find<Konva.Image>('Image').forEach(pictures.release);
    node.destroy();
  };

  /** Puts the nodes on the layer in the order they are drawn. */
  const arrange = () => {
    if (nodes.some(({ node }, i) => elements.children[i] !== node) || elements.children.length !== nodes.length) {
      nodes.forEach(({ node }) => node.remove());
      if (nodes.length > 0) {
        elements.add(...nodes.map(({ node }) => node));
      }
    }
    carried.setAttrs({ x: 0, y: 0, offsetX: 0, offsetY: 0, rotation: 0, scaleX: 1, scaleY: 1 });
    moving.batchDraw();
    elements.batchDraw();
  };

  /** Whether an item is drawn as before: by the element itself, which is another object once it is changed. */
  const unchanged = (before: EditorScene, now: EditorScene) => {
    const were = new Map(before.document.elements.map((e) => [e.id, e]));
    const are = new Map(now.document.elements.map((e) => [e.id, e]));
    const alike = before.document.layers === now.document.layers;
    return (old: Node, d: Drawn) => {
      const id = elementIdOf(d.item);
      return (alike && d.root === d.item.id && were.get(id) === are.get(id)) || same(old.item, d.item);
    };
  };

  const draw = (next: EditorScene, again = false) => {
    const plan = readPlan(next.document);
    if (plan === undefined) {
      return;
    }
    const white = next.background?.light === true;
    // Another ground, other colours: nothing drawn before can stay.
    const anew = again || white !== (scene?.background?.light === true);
    options.onWhite?.(white);
    const before = anew ? undefined : scene;
    const resized =
      scene?.document.canvas.width !== next.document.canvas.width ||
      scene.document.canvas.height !== next.document.canvas.height;
    scene = next;
    labelsFrom = plan.labelsFrom;
    drawn = drawnOf(next.document, drawList(plan, options.words, options.onBroken));
    const free = changeable(
      next.document,
      drawn.map((d) => d.root),
    );
    touchable = drawn.filter((d) => free.has(d.root));
    const old = new Map(nodes.map((n) => [n.item.id, n]));
    const keep = before === undefined ? () => false : unchanged(before, next);
    const kept = new Map(
      drawn.flatMap((d) => {
        const was = old.get(d.item.id);
        return was !== undefined && keep(was, d) ? [[d.item.id, was] as const] : [];
      }),
    );
    // What the live data put on the old drawings goes with them.
    looks.forget(new Set([...old.keys()].filter((id) => !kept.has(id))));
    old.forEach((n, id) => {
      if (!kept.has(id)) {
        discard(n);
      }
    });
    const visible = konva.scaleX() >= labelsFrom;
    nodes = drawn.map((d) => {
      const was = kept.get(d.item.id);
      if (was !== undefined) {
        return { ...was, item: d.item };
      }
      const made = itemNode(d.item);
      made.label?.visible(visible);
      return made;
    });
    arrange();
    looks.again();
    drawBackground(next, anew);
    if (!placed || resized) {
      fit();
    } else {
      mark();
    }
  };

  const drawBackground = (of: EditorScene, anew: boolean) => {
    const { width, height } = of.document.canvas;
    const key = JSON.stringify([width, height, of.background]);
    if (key === backgroundKey && !anew) {
      return;
    }
    backgroundKey = key;
    tiles.clear();
    sheet.remove();
    background.find<Konva.Image>('Image').forEach(pictures.release);
    background.destroyChildren();
    sheet.setAttrs({ width, height, fill: options.colour('surface'), stroke: options.colour('muted') });
    background.add(sheet);
    const ground = groundOf(of.background, of.document.canvas);
    if (ground !== undefined) {
      background.add(ground);
    }
    if (of.background?.kind === 'picture') {
      const { file, vector, opacity } = of.background;
      const node = pictures.node(filePath(file), { x: 0, y: 0, width, height }, vector);
      node.opacity(opacity);
      background.add(node);
    }
    if (placed) {
      viewed();
    }
  };

  /** Takes what is going to move to its own layer. */
  const lift = (ids: readonly string[]) => {
    const going = new Set(ids);
    nodes.forEach(({ node }, i) => {
      if (going.has(drawn[i]?.root ?? '')) {
        node.moveTo(carried);
      }
    });
    elements.batchDraw();
  };

  /** The way of the pointer, led to the grid and the lines of other elements unless that is not wanted. */
  const wayTo = (at: At, freely: boolean): { dx: number; dy: number; guides: readonly Guide[] } => {
    if (gesture === undefined) {
      return { dx: 0, dy: 0, guides: [] };
    }
    const [dx, dy] = [at.x - gesture.from.x, at.y - gesture.from.y];
    const free = { dx, dy, guides: [] };
    if (freely || snapping?.box === undefined) {
      return free;
    }
    const { box, snapper } = snapping;
    if (gesture.kind === 'move') {
      const by = snapper.box(
        { left: box.left + dx, top: box.top + dy, right: box.right + dx, bottom: box.bottom + dy },
        reach(snapWithin),
      );
      return { dx: dx + by.dx, dy: dy + by.dy, guides: by.guides };
    }
    if (gesture.kind === 'corner') {
      const { corner } = gesture;
      const to = snapper.point({ x: corner.x + dx, y: corner.y + dy }, reach(snapWithin));
      return { dx: to.x - corner.x, dy: to.y - corner.y, guides: to.guides };
    }
    // The side that is pulled, where it is a line of the plan: not of what is turned, or grows as a whole.
    if (gesture.kind === 'pull' && gesture.single !== undefined && gesture.frame.rotation === 0 && !isWhole(gesture)) {
      const side = onFrame(gesture.frame, gesture.handle);
      const axes = { x: gesture.handle.x !== 0, y: gesture.handle.y !== 0 };
      const to = snapper.point({ x: side.x + dx, y: side.y + dy }, reach(snapWithin), axes);
      return { dx: to.x - side.x, dy: to.y - side.y, guides: to.guides };
    }
    return free;
  };
  const isWhole = (of: Extract<Gesture, { kind: 'pull' }>) => {
    const element = scene?.document.elements.find((e) => e.id === of.single?.id);
    return element === undefined || isUniform(element);
  };

  /** The change that letting go now would make; `steps`: turned in steps, `freely`: not led to any line. */
  const changeOf = (at: At, { steps, freely }: Keys): { label: string; command: Command } | undefined => {
    if (gesture === undefined || ['pan', 'marquee', 'draw'].includes(gesture.kind)) {
      return undefined;
    }
    const { dx, dy } = wayTo(at, freely);
    switch (gesture.kind) {
      case 'move':
        return { label: 'move', command: moveBy(gesture.ids, dx, dy) };
      case 'corner':
        return { label: 'corner', command: moveCorner(gesture.single.id, gesture.index, dx, dy) };
      case 'rotate':
        return { label: 'rotate', command: rotateBy(gesture.ids, angleOf(gesture, at, steps), gesture.centre) };
      case 'pull': {
        if (gesture.single !== undefined) {
          return { label: 'resize', command: pull(gesture.single, gesture.handle, dx, dy) };
        }
        const { factor, fixed } = growth(gesture, dx, dy);
        const items = new Map(drawn.map((d) => [d.item.id, d.item]));
        return { label: 'resize', command: scaleBy(items, gesture.ids, factor, fixed) };
      }
      default:
        return undefined;
    }
  };

  /** Drawings made for the way go; those of the plan are only taken off. */
  const emptyCarried = () => {
    const own = new Set<Konva.Node>(nodes.map(({ node }) => node));
    [...carried.children].forEach((node) => {
      if (own.has(node)) {
        node.remove();
      } else {
        (node as Konva.Group).find<Konva.Image>('Image').forEach(pictures.release);
        node.destroy();
      }
    });
  };

  /** Where a point that is drawn goes: with Shift even to the one before, else to the lines of the elements and the grid. */
  const pointOf = (at: At, { steps, freely }: Keys): At & { readonly guides: readonly Guide[] } => {
    const before = gesture?.kind === 'draw' ? gesture.points.at(-1) : undefined;
    if (tool !== undefined && steps && before !== undefined) {
      return { ...evenly(tool, before, at), guides: [] };
    }
    return freely || snapping === undefined ? { ...at, guides: [] } : snapping.snapper.point(at, reach(snapWithin));
  };

  /** Shows what is drawn so far, as it will look. */
  const sketch = (of: Extract<Gesture, { kind: 'draw' }>, points: readonly At[]) => {
    emptyCarried();
    const box = boxOf(points[0] ?? of.from, points.at(-1) ?? of.from);
    // A text has no words yet, only its width.
    const framed = of.tool === 'text';
    marquee.setAttrs({ visible: framed, x: box.left, y: box.top, ...sizeOf(box), stroke: options.colour('accent') });
    // Until there are corners for an area it is a line.
    const as = !framed && isClosed(of.tool) && !isComplete(of.tool, points) ? 'polyline' : of.tool;
    const element = framed ? undefined : elementOf(as, points, 1 / konva.scaleX());
    const plan =
      element === undefined || scene === undefined
        ? undefined
        : readPlan({
            ...scene.document,
            elements: [{ ...element, id: 'sketch', layer: scene.document.layers[0]?.id }],
          });
    const [item] = plan === undefined ? [] : drawList(plan, options.words);
    if (item !== undefined) {
      carried.add(itemNode(item).node);
    }
    moving.batchDraw();
    overlay.batchDraw();
  };

  /** Shows a gesture on the way, without changing the plan. */
  const preview = (at: At, keys: Keys) => {
    if (gesture === undefined || scene === undefined) {
      return;
    }
    if (gesture.kind === 'draw') {
      const to = pointOf(at, keys);
      rulers.guide(to.guides);
      sketch(gesture, [...gesture.points, to]);
      return;
    }
    const { steps } = keys;
    const { dx, dy, guides } = wayTo(at, keys.freely);
    rulers.guide(guides);
    if (gesture.kind === 'marquee') {
      const box = boxOf(gesture.from, at);
      marquee.setAttrs({ visible: true, x: box.left, y: box.top, ...sizeOf(box), stroke: options.colour('accent') });
      overlay.batchDraw();
      return;
    }
    if (gesture.kind === 'corner' || (gesture.kind === 'pull' && gesture.single !== undefined)) {
      // One element is drawn anew at its size, so that lines and texts are seen as they will be.
      const change = changeOf(at, keys);
      const single = gesture.single as DrawItem;
      const own = scene.document.elements.filter((e) => e.id === single.id);
      const plan = change && readPlan(change.command({ ...scene.document, elements: own }));
      const [item] = plan === undefined ? [] : drawList(plan, options.words);
      if (item !== undefined) {
        const alone = frameOf([{ item, root: item.id, box: boundsOf(item) }], [item.id]);
        if (gesture.kind === 'pull' && own.every(isUniform)) {
          // Larger as it is, with its state on it.
          const factor = sizeOf(ownBoundsOf(item)).width / sizeOf(ownBoundsOf(single)).width;
          const { x, y } = gesture.handle;
          carried.setAttrs(around(onFrame(gesture.frame, opposite({ x, y })), both(factor)));
        } else {
          emptyCarried();
          carried.add(itemNode(item).node);
        }
        moving.batchDraw();
        mark(alone);
      }
      return;
    }
    const by =
      gesture.kind === 'move'
        ? { x: dx, y: dy }
        : gesture.kind === 'rotate'
          ? around(gesture.centre, { rotation: angleOf(gesture, at, steps) })
          : gesture.kind === 'pull'
            ? around(growth(gesture, dx, dy).fixed, both(growth(gesture, dx, dy).factor))
            : {};
    carried.setAttrs(by);
    marks.setAttrs(by);
    moving.batchDraw();
    overlay.batchDraw();
  };

  /** Remembers the lines of everything that stays. */
  const prepare = (ids: readonly string[]) => {
    const aids = scene?.aids;
    if (aids === undefined || (!aids.snap && aids.grid === undefined)) {
      return;
    }
    const going = new Set(ids);
    snapping = {
      snapper: snapperOf(
        drawn.flatMap((d) => (going.has(d.root) ? [] : [d.box])),
        aids,
      ),
      box: unionOf(drawn.flatMap((d) => (going.has(d.root) ? [d.box] : []))),
    };
  };

  const end = () => {
    if (gesture?.kind === 'draw') {
      options.onDrawing?.(false);
    }
    gesture = undefined;
    moved = false;
    snapping = undefined;
    rulers.guide([]);
    marquee.visible(false);
    marks.setAttrs({ x: 0, y: 0, offsetX: 0, offsetY: 0, rotation: 0, scaleX: 1, scaleY: 1 });
    container.style.cursor = panning ? 'grab' : tool === undefined ? '' : 'crosshair';
  };
  const cancel = () => {
    if (gesture === undefined) {
      return;
    }
    const { kind } = gesture;
    end();
    if (kind !== 'pan' && kind !== 'marquee' && scene !== undefined) {
      emptyCarried();
      arrange();
    }
    mark();
  };

  const pointerAt = (event: PointerEvent | WheelEvent): At => {
    const origin = container.getBoundingClientRect();
    return { x: event.clientX - origin.left, y: event.clientY - origin.top };
  };

  /** Hands over what was drawn. */
  const drew = (points: readonly At[]) => {
    const unit = 1 / konva.scaleX();
    cancel();
    if (tool !== undefined && isComplete(tool, points)) {
      options.onDraw(tool, points, unit);
    }
  };
  const near = (a: At, b: At, pixels: number) => Math.hypot(a.x - b.x, a.y - b.y) <= reach(pixels);

  /**
   * One more corner; the last one again, or the first one of an area, ends. A corner may lie away from where the pointer
   * was pressed, on the grid or a line: the same press again is the same corner, and so is one that is led to it.
   */
  const corner = (of: Extract<Gesture, { kind: 'draw' }>, at: At, keys: Keys) => {
    const { points, pressed } = of;
    const { x, y } = pointOf(at, keys);
    const [first, last] = [points[0], points.at(-1)];
    const again =
      samePlace(last, { x, y }) || [last, pressed].some((p) => p !== undefined && near(p, at, reachOfElement));
    const closes =
      isClosed(of.tool) &&
      (samePlace(first, { x, y }) || [first, of.from].some((p) => p !== undefined && near(p, at, reachOfHandle)));
    if ((again || closes) && isComplete(of.tool, points)) {
      drew(points);
      return;
    }
    if (!again && points.length < mostCorners) {
      gesture = { ...of, points: [...points, { x, y }], pressed: at };
    }
    if (gesture?.kind === 'draw') {
      sketch(gesture, gesture.points);
    }
  };

  const press = (event: PointerEvent) => {
    if (gesture?.kind === 'draw' && wayOf(gesture.tool) === 'corners' && event.button === 0) {
      corner(gesture, toPlan(pointerAt(event)), keysOf(event));
      return;
    }
    if (scene === undefined || gesture !== undefined || event.button > 1) {
      return;
    }
    const screen = pointerAt(event);
    const at = toPlan(screen);
    container.setPointerCapture(event.pointerId);
    if (panning || event.button === 1) {
      event.preventDefault();
      gesture = { kind: 'pan', from: screen, view: { x: konva.x(), y: konva.y() } };
      container.style.cursor = 'grabbing';
      return;
    }
    if (scene.aids !== undefined && (screen.x < rulerSize || screen.y < rulerSize)) {
      // On a ruler: what lies under it is not seen, so it is not meant.
      return;
    }
    if (tool !== undefined) {
      if (!scene.readOnly) {
        prepare([]);
        const { x, y } = pointOf(at, keysOf(event));
        gesture = { kind: 'draw', from: at, tool, points: [{ x, y }], pressed: at };
        options.onDrawing?.(true);
        // Corners are shown at once: the pointer may be let go before it moves.
        moved = wayOf(tool) === 'corners';
      }
      return;
    }
    const frame = frameOf(drawn, scene.selection);
    const ids = [...changeable(scene.document, scene.selection)];
    if (frame !== undefined && !scene.readOnly && ids.length > 0) {
      if (near(turner(frame.frame), at, reachOfHandle)) {
        gesture = { kind: 'rotate', from: at, centre: onFrame(frame.frame, { x: 0, y: 0 }), ids };
        return;
      }
      const index = cornerHandles(frame.single).findIndex((corner) => near(corner, at, reachOfHandle));
      const corner = cornerHandles(frame.single)[index];
      if (corner !== undefined && frame.single !== undefined) {
        gesture = { kind: 'corner', from: at, index, corner, single: frame.single, ids };
        return;
      }
      const handle = handles(frame).find((h) => near(onFrame(frame.frame, h), at, reachOfHandle));
      if (handle !== undefined) {
        gesture = { kind: 'pull', from: at, handle, frame: frame.frame, single: frame.single, ids };
        return;
      }
    }
    const hit = pick(touchable, at, reach(reachOfElement));
    const more = event.shiftKey || event.ctrlKey || event.metaKey;
    if (hit === undefined) {
      gesture = { kind: 'marquee', from: at, add: more ? scene.selection : [] };
      return;
    }
    const chosen = scene.selection.includes(hit);
    if (more) {
      options.onSelect(chosen ? scene.selection.filter((id) => id !== hit) : [...scene.selection, hit]);
      return;
    }
    const next = chosen ? scene.selection : [hit];
    if (!chosen) {
      options.onSelect(next);
    }
    const going = [...changeable(scene.document, next)];
    if (!scene.readOnly && going.length > 0) {
      gesture = { kind: 'move', from: at, hit, ids: going };
    }
  };

  let last: { at: At; keys: Keys } | undefined;
  let frameAsked = 0;
  const move = (event: PointerEvent) => {
    if (gesture === undefined) {
      return;
    }
    const screen = pointerAt(event);
    if (gesture.kind === 'pan') {
      konva.position({ x: gesture.view.x + screen.x - gesture.from.x, y: gesture.view.y + screen.y - gesture.from.y });
      konva.batchDraw();
      return;
    }
    const at = toPlan(screen);
    if (!moved) {
      if (Math.hypot(at.x - gesture.from.x, at.y - gesture.from.y) < reach(clickWithin)) {
        return;
      }
      moved = true;
      if (gesture.kind !== 'marquee' && gesture.kind !== 'draw') {
        lift(gesture.ids);
        prepare(gesture.ids);
      }
    }
    // Once for each frame, however often the pointer reports.
    last = { at, keys: keysOf(event) };
    if (frameAsked === 0) {
      frameAsked = requestAnimationFrame(() => {
        frameAsked = 0;
        if (last !== undefined && moved) {
          preview(last.at, last.keys);
        }
      });
    }
  };

  const release = (event: PointerEvent) => {
    const now = gesture;
    if (now === undefined || scene === undefined) {
      return;
    }
    const at = toPlan(pointerAt(event));
    if (now.kind === 'pan') {
      end();
      viewed();
      return;
    }
    if (now.kind === 'draw') {
      if (wayOf(now.tool) === 'corners') {
        return;
      }
      const [first] = now.points;
      if (moved) {
        const { x, y } = pointOf(at, keysOf(event));
        drew([...now.points, { x, y }]);
      } else if (first !== undefined) {
        // Only a click: one of the usual size, from there on.
        const points = usual(now.tool, first, 1 / konva.scaleX());
        const [dx, dy] = [first.x - (points[0]?.x ?? 0), first.y - (points[0]?.y ?? 0)];
        drew(points.map((p) => ({ x: p.x + dx, y: p.y + dy })));
      }
      return;
    }
    if (now.kind === 'marquee') {
      const found = moved ? within(touchable, boxOf(now.from, at)) : [];
      end();
      options.onSelect([...new Set([...now.add, ...found])]);
      mark();
      return;
    }
    const change = moved ? changeOf(at, keysOf(event)) : undefined;
    const clicked = !moved && now.kind === 'move' && scene.selection.length > 1 ? now.hit : undefined;
    cancel();
    if (clicked !== undefined) {
      options.onSelect([clicked]);
    }
    if (change !== undefined) {
      options.onChange(change.label, change.command);
    }
  };
  const wheel = (event: WheelEvent) => {
    event.preventDefault();
    // Corners far from each other are found by zooming in between.
    if (gesture === undefined || gesture.kind === 'draw') {
      zoomBy(event.deltaY < 0 ? 1.1 : 1 / 1.1, pointerAt(event));
    }
  };
  container.addEventListener('pointerdown', press);
  container.addEventListener('pointermove', move);
  container.addEventListener('pointerup', release);
  container.addEventListener('pointercancel', cancel);
  container.addEventListener('wheel', wheel, { passive: false });

  return {
    konva,
    /** Draws the plan as it is now, and what is selected. A plan that changes ends what the pointer is doing. */
    show(next: EditorScene) {
      rulers.show(next.aids !== undefined);
      grid.show(next.aids, next.document.canvas);
      if (scene?.document === next.document && scene.background === next.background) {
        scene = next;
        mark();
        return;
      }
      cancel();
      draw(next);
    },
    /** Shows the states of the devices. */
    apply(next: ReadonlyMap<string, LiveLook>) {
      looks.apply(next);
    },
    /** Draws everything again, with the colours of now. */
    redraw() {
      if (scene !== undefined) {
        cancel();
        draw(scene, true);
      }
    },
    /** The pointer moves the view instead of selecting. */
    pan(on: boolean) {
      panning = on;
      container.style.cursor = on ? 'grab' : tool === undefined ? '' : 'crosshair';
    },
    /** The pointer draws with this tool, until it is given none. */
    draw(next: Tool | undefined) {
      cancel();
      tool = next;
      container.style.cursor = panning ? 'grab' : next === undefined ? '' : 'crosshair';
    },
    /** The middle of what is seen, and how much of the plan one pixel shows there. */
    middle() {
      const { x, y } = toPlan({ x: konva.width() / 2, y: konva.height() / 2 });
      return { at: { x: Math.round(x), y: Math.round(y) }, unit: 1 / konva.scaleX() };
    },
    /** Where on the plan something is let go that was dragged here from elsewhere, led to the lines and the grid. */
    dropped(event: { readonly clientX: number; readonly clientY: number }): At {
      const origin = container.getBoundingClientRect();
      const at = toPlan({ x: event.clientX - origin.left, y: event.clientY - origin.top });
      cancel();
      prepare([]);
      const { x, y } = snapping?.snapper.point(at, reach(snapWithin)) ?? at;
      snapping = undefined;
      return { x, y };
    },
    /** Ends what is drawn; with nothing begun one of the usual size comes into the middle of what is seen. */
    finish() {
      if (gesture?.kind === 'draw') {
        if (isComplete(gesture.tool, gesture.points)) {
          drew(gesture.points);
        }
      } else if (tool !== undefined && scene !== undefined && !scene.readOnly && gesture === undefined) {
        const { x, y } = toPlan({ x: konva.width() / 2, y: konva.height() / 2 });
        drew(usual(tool, { x: Math.round(x), y: Math.round(y) }, 1 / konva.scaleX()));
      }
    },
    /** Whether something is drawn that is not in the plan yet. */
    isDrawing: () => gesture?.kind === 'draw',
    /** Takes the last corner back; false when nothing is drawn. */
    back() {
      if (gesture?.kind !== 'draw') {
        return false;
      }
      const points = gesture.points.slice(0, -1);
      if (points.length === 0) {
        cancel();
      } else {
        gesture = { ...gesture, points, pressed: undefined };
        sketch(gesture, points);
      }
      return true;
    },
    /** Gives up what the pointer is doing; false when it does nothing. */
    cancel() {
      const busy = gesture !== undefined;
      cancel();
      return busy;
    },
    fit,
    zoomBy,
    panBy(dx: number, dy: number) {
      see(konva.scaleX(), konva.x() + dx, konva.y() + dy);
    },
    /** Brings an element into the middle, near enough to be seen. */
    reveal(id: string) {
      const box = unionOf(drawn.filter((d) => d.root === id).map((d) => d.box));
      if (box !== undefined) {
        const scale = Math.max(konva.scaleX(), labelsFrom);
        const { x, y } = centreOf(box);
        see(scale, konva.width() / 2 - x * scale, konva.height() / 2 - y * scale);
      }
    },
    resize(width: number, height: number) {
      konva.size({ width, height });
      if (placed) {
        viewed();
      } else {
        fit();
      }
    },
    destroy() {
      cancelAnimationFrame(frameAsked);
      container.removeEventListener('pointerdown', press);
      container.removeEventListener('pointermove', move);
      container.removeEventListener('pointerup', release);
      container.removeEventListener('pointercancel', cancel);
      container.removeEventListener('wheel', wheel);
      looks.stop();
      pictures.reset();
      konva.destroy();
    },
  };
}

export type EditorStage = ReturnType<typeof createEditorStage>;

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);
const sizeOf = (box: Box) => ({ width: box.right - box.left, height: box.bottom - box.top });
const boxOf = (a: At, b: At): Box => ({
  left: Math.min(a.x, b.x),
  top: Math.min(a.y, b.y),
  right: Math.max(a.x, b.x),
  bottom: Math.max(a.y, b.y),
});
const around = (point: At, by: object) => ({ ...point, offsetX: point.x, offsetY: point.y, ...by });
const opposite = (handle: Handle): Handle => ({ x: flip(handle.x), y: flip(handle.y) });
const flip = (side: -1 | 0 | 1) => (side === 0 ? 0 : side === 1 ? -1 : 1);
const both = (factor: number) => ({ scaleX: factor, scaleY: factor });

/** How far a turn went, in whole degrees; with Shift in steps of 15. */
function angleOf(gesture: Extract<Gesture, { kind: 'rotate' }>, at: At, steps: boolean): number {
  const { centre, from } = gesture;
  const angle = (of: At) => (Math.atan2(of.y - centre.y, of.x - centre.x) * 180) / Math.PI;
  const step = steps ? 15 : 1;
  return Math.round((angle(at) - angle(from)) / step) * step;
}

/** How much larger several elements become when a corner is pulled, and the corner that stays. */
function growth(gesture: Extract<Gesture, { kind: 'pull' }>, dx: number, dy: number) {
  const { frame, handle } = gesture;
  const { width, height } = sizeOf(frame);
  const fixed = onFrame(frame, opposite(handle));
  const wider = width === 0 ? 0 : (width + dx * handle.x) / width;
  const higher = height === 0 ? 0 : (height + dy * handle.y) / height;
  return { factor: Math.max(0.05, wider, higher), fixed };
}
