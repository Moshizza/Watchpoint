// @vitest-environment happy-dom
import 'vitest-canvas-mock';
import type { Pictures } from '@watchpoint/operation/synoptics';
import type Konva from 'konva';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { openDocument, type PlanDocument } from './document.ts';
import { createEditorStage, type EditorScene, type EditorStageOptions } from './editorStage.ts';
import type { Command } from './history.ts';
import { rulerSize } from './stageAids.ts';

const pictures: Pictures = {
  hold: () => ({ image: Promise.resolve(undefined), release: () => undefined }),
  close: () => undefined,
};

function documentOf(elements: object[]): PlanDocument {
  return openDocument({
    schemaVersion: 1,
    id: 'p1',
    kind: 'plan',
    name: { en: 'Plan' },
    canvas: { width: 800, height: 600 },
    layers: [{ id: 'l', name: {} }],
    elements: elements.map((e, i) => ({ id: `e${String(i)}`, layer: 'l', ...e })),
  }) as PlanDocument;
}

const rect = (x: number, y: number, more: object = {}) => ({
  type: 'shape',
  shape: 'rect',
  x,
  y,
  w: 100,
  h: 50,
  fill: '#112233',
  ...more,
});

let undo: (() => void)[] = [];
afterEach(() => {
  undo.forEach((step) => {
    step();
  });
  undo = [];
});

/** The plan fills the drawing one to one: a screen pixel is a unit of the plan. */
function setup(elements: object[], more: Partial<EditorScene> = {}, options: Partial<EditorStageOptions> = {}) {
  const container = document.createElement('div');
  // With aids there are rulers beside the plan.
  const rulers = more.aids === undefined ? 0 : rulerSize;
  Object.defineProperty(container, 'clientWidth', { value: 800 + rulers });
  Object.defineProperty(container, 'clientHeight', { value: 600 + rulers });
  container.setPointerCapture = () => undefined;
  document.body.append(container);
  const frames = vi.spyOn(window, 'requestAnimationFrame').mockImplementation((run) => {
    run(0);
    return 0;
  });
  let scene: EditorScene = {
    document: documentOf(elements),
    background: undefined,
    selection: [],
    readOnly: false,
    ...more,
  };
  const changes: string[] = [];
  const drawings: { tool: string; points: readonly { x: number; y: number }[] }[] = [];
  const stage = createEditorStage(container, {
    pictures,
    rtl: false,
    colour: () => '#000000',
    onBroken: () => undefined,
    words: { culture: 'en', words: { deleted: '', unavailable: '', broken: '' } },
    ...options,
    onDraw: (tool, points) => {
      drawings.push({ tool, points });
    },
    onSelect: (selection) => {
      scene = { ...scene, selection };
      stage.show(scene);
    },
    onChange: (label, command: Command) => {
      changes.push(label);
      scene = { ...scene, document: command(scene.document) };
      stage.show(scene);
    },
  });
  stage.show(scene);
  undo.push(
    () => frames.mockRestore(),
    () => {
      stage.destroy();
      container.remove();
    },
  );
  const pointer = (type: string, x: number, y: number, init: object = {}) =>
    container.dispatchEvent(
      Object.assign(new MouseEvent(type, { clientX: x + rulers, clientY: y + rulers, button: 0, ...init }), {
        pointerId: 1,
      }),
    );
  const [, , elementsLayer, moving, overlay] = stage.konva.getLayers() as [
    unknown,
    unknown,
    Konva.Layer,
    Konva.Layer,
    Konva.Layer,
  ];
  return {
    stage,
    changes,
    drawings,
    pointer,
    drag(from: readonly [number, number], to: readonly [number, number], init: object = {}) {
      pointer('pointerdown', ...from, init);
      pointer('pointermove', ...to, init);
      pointer('pointerup', ...to, init);
    },
    scene: () => scene,
    show(next: Partial<EditorScene>) {
      scene = { ...scene, ...next };
      stage.show(scene);
    },
    elementsLayer,
    moving,
    overlay,
    ids: () => elementsLayer.children.map((n) => n.id()),
    carried: () => (moving.children[0] as Konva.Group).children.map((n) => n.id()),
  };
}

const element = (of: { scene(): EditorScene }, i = 0) => of.scene().document.elements[i];

describe('the drawing in the editor', () => {
  it('SYN-U-056 a click selects the uppermost element, with Shift more of them, beside them nothing', () => {
    const s = setup([rect(10, 10), rect(50, 20), rect(300, 300)]);
    s.drag([70, 30], [70, 30]);
    expect(s.scene().selection).toEqual(['e1']);
    s.drag([310, 310], [310, 310], { shiftKey: true });
    expect(s.scene().selection).toEqual(['e1', 'e2']);
    s.drag([70, 30], [70, 30], { shiftKey: true });
    expect(s.scene().selection).toEqual(['e2']);
    s.drag([600, 100], [600, 100]);
    expect(s.scene().selection).toEqual([]);
    expect(s.changes).toEqual([]);
  });

  it('SYN-U-224 an outline without a filling is taken at its line, so that what is inside can be selected', () => {
    const s = setup([rect(100, 100), rect(50, 50, { w: 400, h: 300, fill: undefined })]);
    s.drag([150, 120], [150, 120]);
    expect(s.scene().selection).toEqual(['e0']);
    s.drag([50, 200], [50, 200]);
    expect(s.scene().selection).toEqual(['e1']);
  });

  it('SYN-U-225 a frame drawn on the plan selects what lies wholly in it, a group only with everything in it', () => {
    const s = setup([
      rect(100, 100),
      rect(0, 0, { w: 700, h: 500, fill: undefined }),
      { type: 'group', x: 0, y: 0, children: ['e3', 'e4'] },
      rect(100, 200),
      rect(600, 400),
    ]);
    s.drag([80, 80], [300, 300]);
    expect(s.scene().selection).toEqual(['e0']);
    s.drag([720, 550], [80, 80]);
    expect(s.scene().selection).toEqual(['e0', 'e2']);
  });

  it('SYN-U-226 dragging moves everything selected, as one change when the pointer is let go', () => {
    const s = setup([rect(10, 10), rect(200, 10), rect(400, 400)], { selection: ['e0', 'e1'] });
    s.pointer('pointerdown', 20, 20);
    s.pointer('pointermove', 50, 30);
    s.pointer('pointermove', 60, 40);
    expect(s.carried()).toEqual(['e0', 'e1']);
    expect(s.ids()).toEqual(['e2']);
    expect(s.changes).toEqual([]);
    s.pointer('pointerup', 60, 40);
    expect(s.changes).toEqual(['move']);
    expect([element(s, 0)?.x, element(s, 0)?.y, element(s, 1)?.x]).toEqual([50, 30, 240]);
    expect(s.ids()).toEqual(['e0', 'e1', 'e2']);
    expect(s.carried()).toEqual([]);
  });

  it('SYN-U-227 Escape while dragging puts everything back and changes nothing', () => {
    const s = setup([rect(10, 10), rect(200, 10)]);
    const before = s.scene().document;
    s.pointer('pointerdown', 20, 20);
    s.pointer('pointermove', 90, 90);
    expect(s.stage.cancel()).toBe(true);
    s.pointer('pointerup', 90, 90);
    expect(s.scene().document).toBe(before);
    expect(s.ids()).toEqual(['e0', 'e1']);
    expect(s.stage.cancel()).toBe(false);
  });

  it('SYN-U-061 a side is pulled and the plan turned by the handles; with Shift in steps of 15 degrees', () => {
    const s = setup([rect(100, 100)], { selection: ['e0'] });
    s.drag([200, 125], [240, 125]);
    expect(element(s)).toMatchObject({ x: 100, y: 100, w: 140, h: 50 });
    // The handle for turning stands above the middle (170, 125).
    s.drag([170, 74], [215, 80], { shiftKey: true });
    expect(element(s)?.rotation).toBe(45);
    expect(s.changes).toEqual(['resize', 'rotate']);
    expect(s.ids()).toEqual(['e0']);
    expect(s.carried()).toEqual([]);
  });

  it('SYN-U-228 a plan that can only be looked at is selected on, never changed', () => {
    const s = setup([rect(100, 100)], { readOnly: true });
    s.drag([120, 120], [300, 300]);
    expect(s.scene().selection).toEqual(['e0']);
    s.drag([200, 125], [240, 125]);
    expect(s.changes).toEqual([]);
  });

  it('SYN-U-268 what is dragged near the line of another element goes to it, with a guide until it is let go', () => {
    const s = setup([rect(10, 10), rect(300, 200)], { aids: { snap: true, grid: undefined } });
    const guides = () => s.overlay.find('.guide').length;
    s.pointer('pointerdown', 20, 20);
    s.pointer('pointermove', 307, 100);
    expect(guides()).toBe(1);
    s.pointer('pointerup', 307, 100);
    expect(guides()).toBe(0);
    // Its left side was at 297.
    expect(element(s)).toMatchObject({ x: 300, y: 90 });
    // Its own place holds it back no more than the empty plan does.
    s.drag([310, 100], [310, 105]);
    expect(element(s)).toMatchObject({ x: 300, y: 95 });
    s.drag([310, 105], [310, 100]);
    // With Ctrl it goes where the pointer is.
    s.pointer('pointerdown', 310, 100);
    s.pointer('pointermove', 313, 120, { ctrlKey: true });
    s.pointer('pointermove', 314, 120, { ctrlKey: true });
    s.pointer('pointerup', 314, 120, { ctrlKey: true });
    expect(element(s)?.x).toBe(304);
  });

  it('SYN-U-269 a pulled side goes to the grid and to other elements; what is turned is pulled freely', () => {
    const s = setup([rect(100, 100), rect(400, 300, { rotation: 30 })], {
      selection: ['e0'],
      aids: { snap: true, grid: 20 },
    });
    s.drag([200, 125], [247, 125]);
    expect(element(s)).toMatchObject({ x: 100, w: 140 });
    s.show({ selection: ['e1'] });
    const right = { x: 400 + 100 * Math.cos(Math.PI / 6) - 25 * 0.5, y: 300 + 100 * 0.5 + 25 * Math.cos(Math.PI / 6) };
    s.drag([right.x, right.y], [right.x + 14 * Math.cos(Math.PI / 6), right.y + 14 * 0.5]);
    expect(Number(element(s, 1)?.w)).toBeCloseTo(114, 0);
  });

  it('SYN-U-279 a press on a ruler takes nothing that lies hidden under it, and leaves what is selected', () => {
    // The plan is moved so that its first element lies under both rulers.
    const s = setup([rect(0, 0), rect(300, 300)], { aids: { snap: false }, selection: ['e1'] });
    s.stage.panBy(-rulerSize, -rulerSize);
    // Counted from the corner between the rulers: on the upper one, and on the left one.
    s.drag([20, -5], [50, 40]);
    s.drag([-5, 20], [50, 40]);
    expect(s.scene().selection).toEqual(['e1']);
    expect(s.changes).toEqual([]);
    // Beside the rulers it is taken as ever.
    s.drag([20, 20], [20, 20]);
    expect(s.scene().selection).toEqual(['e0']);
  });

  it('SYN-U-283 draws a box by dragging, led to other elements, and selects and moves nothing meanwhile', () => {
    const s = setup([rect(100, 100)], { aids: { snap: true } });
    s.stage.draw('rect');
    // The corner is led to the right side of what is there, at 200.
    s.drag([202, 112], [300, 180]);
    expect(s.drawings).toEqual([
      {
        tool: 'rect',
        points: [
          { x: 200, y: 112 },
          { x: 300, y: 180 },
        ],
      },
    ]);
    // Begun on an element: a drawing all the same.
    s.drag([120, 120], [160, 140], { ctrlKey: true });
    expect(s.drawings[1]?.points[0]).toEqual({ x: 120, y: 120 });
    expect(s.changes).toEqual([]);
    expect(s.scene().selection).toEqual([]);
    // A click puts one of the usual size there.
    s.drag([400, 400], [400, 400]);
    expect(s.drawings[2]?.points[0]).toEqual({ x: 400, y: 400 });
    // With Shift both sides are equal.
    s.drag([400, 400], [440, 420], { shiftKey: true });
    expect(s.drawings[3]?.points[1]).toEqual({ x: 440, y: 440 });
    expect(s.drawings).toHaveLength(4);
    s.stage.draw(undefined);
    s.drag([120, 120], [120, 120]);
    expect(s.scene().selection).toEqual(['e0']);
  });

  it('SYN-U-284 takes corner by corner, the last one twice or the first one again to end', () => {
    const s = setup([]);
    const click = (x: number, y: number) => {
      s.drag([x, y], [x, y]);
    };
    s.stage.draw('zone');
    click(10, 10);
    s.pointer('pointermove', 60, 12);
    expect(s.carried()).toHaveLength(1);
    click(100, 10);
    // Too few corners to end.
    click(100, 10);
    expect(s.drawings).toEqual([]);
    click(100, 90);
    click(11, 11);
    expect(s.drawings.map((d) => d.points)).toEqual([
      [
        { x: 10, y: 10 },
        { x: 100, y: 10 },
        { x: 100, y: 90 },
      ],
    ]);
    expect(s.carried()).toEqual([]);
    s.stage.draw('polyline');
    click(10, 10);
    click(50, 50);
    click(50, 50);
    expect(s.drawings[1]).toMatchObject({ tool: 'polyline', points: [{ x: 10 }, { x: 50 }] });
  });

  it.each([
    // The last corner goes ten units on to the grid, or five to the side of another element, or level with the one before.
    ['the grid', { aids: { snap: false, grid: 40 } }, [290, 210], { x: 280, y: 200 }, {}],
    ['another element', { aids: { snap: true } }, [295, 215], { x: 300, y: 215 }, {}],
    ['steps of 45 degrees', {}, [290, 60], { x: 290.8, y: 40 }, { shiftKey: true }],
  ] as const)(
    'SYN-U-289 a corner led to %s ends by a second click at the same place',
    (_, more, [x, y], corner, keys) => {
      const s = setup([rect(300, 400)], more);
      s.stage.draw('polyline');
      s.drag([40, 40], [40, 40]);
      s.drag([x, y], [x, y], keys);
      s.drag([x, y], [x, y], keys);
      expect(s.drawings).toHaveLength(1);
      expect(s.drawings[0]?.points).toHaveLength(2);
      expect(s.drawings[0]?.points[1]?.x).toBeCloseTo(corner.x, 1);
      expect(s.drawings[0]?.points[1]?.y).toBeCloseTo(corner.y, 1);
    },
  );

  it('SYN-U-290 an area whose first corner was led to the grid is closed by a click where that one was made', () => {
    const s = setup([], { aids: { snap: false, grid: 40 } });
    const click = (x: number, y: number) => {
      s.drag([x, y], [x, y]);
    };
    s.stage.draw('zone');
    click(55, 55);
    click(200, 40);
    click(200, 200);
    click(55, 55);
    expect(s.drawings[0]?.points).toEqual([
      { x: 40, y: 40 },
      { x: 200, y: 40 },
      { x: 200, y: 200 },
    ]);
  });

  it('SYN-U-285 by key: Enter ends or puts one into the middle, Backspace takes a corner back, Escape gives up', () => {
    const s = setup([]);
    const click = (x: number, y: number) => {
      s.drag([x, y], [x, y]);
    };
    s.stage.draw('polygon');
    [10, 100, 200].forEach((x) => {
      click(x, x === 100 ? 90 : 10);
    });
    click(300, 300);
    expect(s.stage.back()).toBe(true);
    s.stage.finish();
    expect(s.drawings.map((d) => d.points.map((p) => p.x))).toEqual([[10, 100, 200]]);
    click(10, 10);
    expect(s.stage.cancel()).toBe(true);
    expect(s.stage.cancel()).toBe(false);
    expect(s.stage.back()).toBe(false);
    // Nothing begun: one of the usual size, in the middle of what is seen.
    s.stage.finish();
    const xs = s.drawings[1]?.points.map((p) => p.x) ?? [];
    expect((Math.min(...xs) + Math.max(...xs)) / 2).toBe(400);
    // Not on a plan that can only be looked at, and not without a tool.
    s.show({ readOnly: true });
    s.stage.finish();
    s.drag([10, 10], [90, 90]);
    s.show({ readOnly: false });
    s.stage.draw(undefined);
    s.stage.finish();
    expect(s.drawings).toHaveLength(2);
  });

  it('SYN-U-309 one corner is dragged by its own handle, led to other elements, and the others stay', () => {
    const points = [
      [0, 0],
      [100, 0],
      [100, 80],
    ];
    const zone = { type: 'zone', x: 200, y: 200, points };
    const s = setup([zone, rect(400, 100)], { aids: { snap: true }, selection: ['e0'] });
    s.pointer('pointerdown', 300, 280);
    s.pointer('pointermove', 397, 300);
    expect(s.carried()).toHaveLength(1);
    s.pointer('pointerup', 397, 300);
    expect(s.changes).toEqual(['corner']);
    // To the left side of the other element, at 400.
    expect(element(s)?.points).toEqual([
      [0, 0],
      [100, 0],
      [200, 100],
    ]);
    // Escape puts it back.
    s.pointer('pointerdown', 200, 200);
    s.pointer('pointermove', 150, 150);
    s.stage.cancel();
    s.pointer('pointerup', 150, 150);
    expect(s.changes).toEqual(['corner']);
    // Not of what is locked, or on a plan that can only be looked at.
    s.show({ readOnly: true });
    s.drag([200, 200], [150, 150]);
    expect(s.changes).toEqual(['corner']);
  });

  it('SYN-U-261 what is locked does not react on the drawing: what lies under it does', () => {
    const s = setup([rect(100, 100), rect(90, 90, { w: 150, h: 150, locked: true })]);
    s.drag([110, 110], [110, 110]);
    expect(s.scene().selection).toEqual(['e0']);
    // A frame around both takes only the free one.
    s.drag([250, 250], [80, 80]);
    expect(s.scene().selection).toEqual(['e0']);
    s.drag([250, 250], [250, 250]);
    expect(s.scene().selection).toEqual([]);
  });

  it('SYN-U-229 a change draws only the elements it changed; the others keep their nodes', () => {
    const s = setup([rect(10, 10), rect(200, 10), { type: 'group', children: ['e3'] }, rect(400, 10)]);
    const nodes = [...s.elementsLayer.children];
    s.drag([20, 20], [30, 20]);
    const after = [...s.elementsLayer.children];
    expect(after[0]).not.toBe(nodes[0]);
    expect(after.slice(1)).toEqual(nodes.slice(1));
    // A child is drawn again when its group moves.
    s.drag([410, 20], [420, 20]);
    expect(s.elementsLayer.children[2]).not.toBe(nodes[2]);
    expect(s.elementsLayer.children[1]).toBe(nodes[1]);
  });

  it('SYN-U-230 the handles have the same size on the screen however far the view is zoomed', () => {
    const s = setup([rect(100, 100)], { selection: ['e0'] });
    const onScreen = () => {
      const knob = s.overlay.find<Konva.Rect>('Rect').find((r) => r.width() === r.height());
      return (knob?.width() ?? 0) * s.stage.konva.scaleX();
    };
    const before = onScreen();
    s.stage.zoomBy(4);
    expect(before).toBeGreaterThan(0);
    expect(onScreen()).toBeCloseTo(before);
  });

  it('SYN-U-372 the white sheet of a picture lies between the sheet of the plan and the picture', () => {
    const { stage } = setup([], { background: { kind: 'picture', file: 'f', vector: true, opacity: 1, light: true } });
    const nodes = (stage.konva.getLayers()[0] as Konva.Layer).getChildren();
    expect(nodes.map((node) => node.name() || node.getClassName())).toEqual(['Rect', 'ground', 'Image']);
    expect(nodes[1]?.attrs).toMatchObject({ fill: '#ffffff' });
  });

  it('SYN-U-375 draws all again in the colours that go with it when the ground of the plan changes', () => {
    let white = false;
    const { stage, scene } = setup(
      [{ id: 'a', layer: 'l', type: 'text', x: 10, y: 10, text: { en: 'Hall' } }],
      {},
      {
        colour: () => (white ? '#0f0f0f' : '#f0f0f0'),
        onWhite: (next) => {
          white = next;
        },
      },
    );
    const fill = () =>
      stage.konva
        .find<Konva.Text>('Text')
        .find((node) => node.text() === 'Hall')
        ?.fill();
    expect(fill()).toBe('#f0f0f0');
    const background = { kind: 'picture', file: 'f', vector: true, opacity: 1 } as const;
    stage.show({ ...scene(), background: { ...background, light: true } });
    expect(fill()).toBe('#0f0f0f');
    stage.show({ ...scene(), background });
    expect(fill()).toBe('#f0f0f0');
  });

  it('SYN-U-371 the whole picture of a tiled background lies on the sheet of the plan, under its finer tiles', () => {
    const pyramid = { width: 1600, height: 1200, tileSize: 512, levels: 3 };
    const { stage } = setup([], { background: { kind: 'tiles', file: 'f', pyramid, opacity: 1 } });
    const layer = stage.konva.getLayers()[0] as Konva.Layer;
    const [sheet, whole, ...finer] = layer.getChildren();
    expect(sheet?.getClassName()).toBe('Rect');
    expect(whole?.size()).toEqual({ width: 800, height: 600 });
    expect(finer.length).toBeGreaterThan(0);
    expect(finer.every((node) => node.width() < 800)).toBe(true);
  });
});
