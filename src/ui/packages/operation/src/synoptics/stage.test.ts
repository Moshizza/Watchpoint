// @vitest-environment happy-dom
import 'vitest-canvas-mock';
import type { ApiClient } from '@watchpoint/api-client';
import { applyTheme, themeOf, type ThemeVariables } from '@watchpoint/ui';
import type Konva from 'konva';
import { describe, expect, it, vi } from 'vitest';
import { readPlan } from './document.ts';
import { drawList, type DrawItem } from './drawList.ts';
import { createPictures, type Pictures } from './pictures.ts';
import { createPlanStage, type Scene } from './stage.ts';
import { createPalette } from './theme.ts';
import type { LiveLook } from './looks.ts';
import { levelFor, tilesIn } from './tiles.ts';

function required<T>(value: T | undefined): T {
  if (value === undefined) {
    throw new Error('missing');
  }
  return value;
}

const options = { culture: 'en', words: { deleted: 'gone', unavailable: 'later', broken: 'broken' } };

/** Pictures that all arrive, or none of which does. */
const arriving: Pictures = {
  hold: () => ({ image: Promise.resolve(document.createElement('canvas')), release: () => undefined }),
  close: () => undefined,
};

function setup(
  size = { width: 800, height: 600 },
  colour = () => '#000000',
  reducedMotion = false,
  pictures?: Pictures,
  onActivate?: (item: DrawItem, double: boolean) => void,
) {
  const container = document.createElement('div');
  Object.defineProperty(container, 'clientWidth', { value: size.width });
  Object.defineProperty(container, 'clientHeight', { value: size.height });
  document.body.append(container);
  const asked: string[] = [];
  const api = {
    download: (_method: string, path: string) => {
      asked.push(path);
      return Promise.reject(new Error('none'));
    },
  } as unknown as ApiClient;
  const broken = vi.fn();
  const stage = createPlanStage(container, {
    pictures: pictures ?? createPictures(api),
    rtl: false,
    colour,
    onBroken: broken,
    reducedMotion,
    ...(onActivate === undefined ? {} : { onActivate }),
  });
  return { stage, asked, broken };
}

const items = (elements: object[]) =>
  drawList(
    required(
      readPlan({
        schemaVersion: 1,
        canvas: { width: 1600, height: 1200 },
        layers: [{ id: 'l', name: {} }],
        elements: elements.map((e, i) => ({ id: `e${String(i)}`, layer: 'l', ...e })),
      }),
    ),
    options,
  );

const scene = (of: DrawItem[], more: Partial<Scene> = {}): Scene => ({
  width: 1600,
  height: 1200,
  items: of,
  background: undefined,
  symbolsFrom: 0.25,
  labelsFrom: 0.6,
  ...more,
});

describe('plan stage', () => {
  it('SYN-U-027 draws every kind of shape of the draw list', () => {
    const { stage, asked, broken } = setup();
    const all = items([
      { type: 'shape', shape: 'rect' },
      { type: 'shape', shape: 'ellipse' },
      { type: 'shape', shape: 'arrow' },
      {
        type: 'zone',
        points: [
          [0, 0],
          [10, 0],
          [10, 10],
        ],
      },
      { type: 'cameraCone' },
      { type: 'text', text: { en: '<b>hi</b>' } },
      { type: 'device', device: 'd', symbol: 'ac.door', label: { en: 'Door' } },
      { type: 'image', file: 'f' },
    ]);
    stage.show(scene(all));

    expect(broken).not.toHaveBeenCalled();
    for (const item of all) {
      expect(stage.konva.findOne(`#${item.id}`)).toBeDefined();
    }
    // A symbol whose state is not known is asked for as unknown.
    expect(asked).toEqual(['/api/v1/symbols/ac.door/unknown.svg', '/api/v1/files/f/content']);
    stage.destroy();
  });

  it('SYN-U-028 puts a placeholder for an item that throws and draws the others', () => {
    const { stage, broken } = setup();
    const good = required(items([{ type: 'shape', shape: 'rect' }])[0]);
    const bad = { ...good, id: 'bad', shapes: null as unknown as DrawItem['shapes'] };
    stage.show(scene([bad, good]));

    expect(broken.mock.calls.map((c) => c[0] as string)).toEqual(['bad']);
    expect(stage.konva.findOne('#bad')).toBeDefined();
    expect(stage.konva.findOne(`#${good.id}`)).toBeDefined();
    stage.destroy();
  });

  it('SYN-U-031 shows items by zoom: symbols and labels from their level of detail', () => {
    const { stage } = setup();
    stage.show(
      scene(
        items([
          { type: 'device', device: 'd', label: { en: 'Door' } },
          { type: 'text', text: { en: 'x' }, maxZoom: 1 },
        ]),
      ),
    );
    const visible = (id: string) => stage.konva.findOne(`#${id}`)?.visible();
    // The whole plan on 800 × 600 is at half size: symbols, no labels yet.
    expect([visible('e0'), visible('e1')]).toEqual([true, true]);
    stage.zoomBy(0.4);
    expect([visible('e0'), visible('e1')]).toEqual([false, true]);
    stage.zoomBy(10);
    expect([visible('e0'), visible('e1')]).toEqual([true, false]);
    stage.destroy();
  });

  it('SYN-U-154 picks the level of the zoom and asks only for the tiles seen', () => {
    const pyramid = { width: 4096, height: 2048, tileSize: 512, levels: 4 };
    expect([0.1, 0.25, 0.5, 1, 3].map((s) => levelFor(pyramid, s))).toEqual([0, 1, 2, 3, 3]);
    expect(tilesIn(pyramid, 3, { left: 600, top: 0, right: 1100, bottom: 100 }).map((t) => [t.x, t.y])).toEqual([
      [1, 0],
      [2, 0],
    ]);
    expect(tilesIn(pyramid, 0, { left: -50, top: -50, right: 9000, bottom: 9000 })).toEqual([
      { z: 0, x: 0, y: 0, left: 0, top: 0, width: 4096, height: 2048 },
    ]);

    const { stage, asked } = setup();
    stage.show(scene([], { width: 4096, height: 2048, background: { kind: 'tiles', file: 'f', pyramid, opacity: 1 } }));
    expect(asked[0]).toBe('/api/v1/synoptics/tiles/f/0/0/0.png');
    expect(asked.every((p) => /tiles\/f\/[01]\//.test(p))).toBe(true);
    stage.destroy();
  });

  it('SYN-U-372 puts a white sheet under a picture that asks for one, under its tiles too, fully white under a faint one', () => {
    const pyramid = { width: 4096, height: 2048, tileSize: 512, levels: 4 };
    const { stage } = setup();
    const layer = () => stage.konva.getLayers()[0]?.getChildren() ?? [];
    for (const kind of [{ kind: 'picture', vector: true } as const, { kind: 'tiles', pyramid } as const]) {
      const size = { width: 4096, height: 2048 };
      stage.show(scene([], { ...size, background: { ...kind, file: 'f', opacity: 0.5, light: true } }));
      const [ground, ...pictures] = layer();
      expect(ground?.attrs).toMatchObject({ ...size, fill: '#ffffff' });
      expect(ground?.opacity()).toBe(1);
      expect(pictures.length).toBeGreaterThan(0);
      expect(pictures.every((node) => node.opacity() === 0.5)).toBe(true);
      expect(pictures.every((node) => node.getClassName() === 'Image')).toBe(true);
      stage.show(scene([], { ...size, background: { ...kind, file: 'f', opacity: 0.5 } }));
      expect(layer().every((node) => node.getClassName() === 'Image')).toBe(true);
    }
    stage.destroy();
  });

  it('SYN-U-375 has the colours of the light theme on a white ground in every theme, under tiles too', async () => {
    const container = document.createElement('div');
    Object.defineProperty(container, 'clientWidth', { value: 800 });
    Object.defineProperty(container, 'clientHeight', { value: 600 });
    document.body.append(container);
    const palette = createPalette(container);
    const symbols: string[] = [];
    vi.spyOn(HTMLImageElement.prototype, 'decode').mockImplementation(function (this: HTMLImageElement) {
      symbols.push(decodeURIComponent(this.src));
      return Promise.resolve();
    });
    const api = {
      download: () =>
        Promise.resolve({ blob: new Blob(['<svg fill="var(--wp-state-fault)"/>'], { type: 'image/svg+xml' }) }),
    } as unknown as ApiClient;
    const { variable, ...colours } = palette;
    const stage = createPlanStage(container, {
      pictures: createPictures(api, undefined, variable),
      rtl: false,
      onBroken: vi.fn(),
      ...colours,
    });
    const of = items([
      { type: 'text', text: { en: 'Hall' } },
      { type: 'text', text: { en: 'Red' }, colour: '#ff0000' },
      { type: 'device', device: 'd', symbol: 'ac.door', label: { en: 'Door' } },
    ]);
    const look = { state: 'fault', symbol: 'ac.door', visible: true, blink: false, noReading: false } as LiveLook;
    const fillOf = (text: string) =>
      stage.konva
        .find<Konva.Text>('Text')
        .find((node) => node.text() === text)
        ?.fill() as string;
    const seen = () => [
      fillOf('Hall'),
      fillOf('Red'),
      fillOf('Door'),
      stage.konva.find<Konva.Circle>('Circle').map((ring) => ring.stroke()),
    ];
    const [darkTheme, lightTheme, highContrastTheme] = [themeOf('dark'), themeOf('light'), themeOf('high-contrast')];
    const as = (theme: ThemeVariables) => [
      theme['--wp-text'],
      '#ff0000',
      theme['--wp-text'],
      expect.arrayContaining([theme['--wp-state-fault']]) as unknown,
    ];
    const pyramid = { width: 1600, height: 1200, tileSize: 512, levels: 3 };

    // The page of the test does not hand its variables down.
    applyTheme('dark', container);
    stage.show(scene(of));
    stage.apply(new Map([['e2', look]]));
    expect(seen()).toEqual(as(darkTheme));
    await vi.waitFor(() => {
      expect(symbols.some((source) => source.includes(`fill="${darkTheme['--wp-state-fault']}"`))).toBe(true);
    });

    stage.show(scene(of, { background: { kind: 'tiles', file: 'f', pyramid, opacity: 0.5, light: true } }));
    expect(seen()).toEqual(as(lightTheme));
    await vi.waitFor(() => {
      expect(symbols.some((source) => source.includes(`fill="${lightTheme['--wp-state-fault']}"`))).toBe(true);
    });

    // Another theme while the plan is open changes nothing on the white ground, and all without it.
    applyTheme('high-contrast', container);
    stage.redraw();
    expect(seen()).toEqual(as(lightTheme));
    stage.show(scene(of));
    expect(seen()).toEqual(as(highContrastTheme));

    // SYN-U-387 The site gets another look while the plan is open: the white ground has its colours for light.
    const own = { light: { 'state-fault': '#7a2f9a' }, dark: { 'state-fault': '#c9a0ff' } };
    applyTheme('dark', container, 'ocean', own);
    stage.show(scene(of, { background: { kind: 'tiles', file: 'f', pyramid, opacity: 0.5, light: true } }));
    expect(seen()).toEqual(as(themeOf('light', 'ocean', own)));
    expect(themeOf('light', 'ocean', own)['--wp-state-fault']).toBe('#7a2f9a');
    stage.destroy();
    container.remove();
    vi.restoreAllMocks();
  });

  it('SYN-U-159 fits a plan whose place has no size at the first size it gets', () => {
    const { stage } = setup({ width: 0, height: 0 });
    stage.show(scene(items([{ type: 'shape', shape: 'rect' }])));
    expect(stage.view()).toBeUndefined();

    stage.resize(800, 600);
    expect(stage.view()).toEqual({ x: 0, y: 0, scale: 0.5, width: 1600, height: 1200 });

    // Seen from there, it stays: also when the same plan is shown again.
    stage.zoomBy(2);
    const chosen = stage.view();
    stage.show(scene(items([{ type: 'shape', shape: 'rect' }])));
    stage.resize(700, 500);
    expect(stage.view()).toEqual(chosen);
    stage.destroy();
  });

  it('SYN-U-160 draws again with the colours of now, seen from the same place', () => {
    let colour = '#111111';
    const { stage } = setup({ width: 800, height: 600 }, () => colour);
    stage.show(scene(items([{ type: 'text', text: { en: 'x' } }])));
    stage.zoomBy(2);
    const before = stage.view();
    const fill = () => stage.konva.findOne('Text')?.getAttr('fill') as string;
    expect(fill()).toBe('#111111');

    colour = '#eeeeee';
    stage.redraw();
    expect(fill()).toBe('#eeeeee');
    expect(stage.view()).toEqual(before);
    stage.destroy();
  });

  it('SYN-U-158 keeps the pictures that are drawn and a limited number of others, and closes the rest', async () => {
    const closed: string[] = [];
    vi.stubGlobal('createImageBitmap', (blob: Blob) =>
      blob.text().then((name) => ({ name, close: () => closed.push(name) })),
    );
    const api = {
      download: (_method: string, path: string) => Promise.resolve({ blob: new Blob([path], { type: 'image/png' }) }),
    } as unknown as ApiClient;
    const pictures = createPictures(api, 2);
    const drawn = pictures.hold('drawn');
    const others = ['a', 'b', 'c'].map((path) => pictures.hold(path));
    await Promise.all(others.map((o) => o.image));
    others.forEach((o) => {
      o.release();
    });
    await vi.waitFor(() => expect(closed).toEqual(['a']));
    // Used again, `b` is the last used: `c` goes first.
    pictures.hold('b').release();
    pictures.hold('d').release();
    await vi.waitFor(() => expect(closed).toEqual(['a', 'c']));

    await drawn.image;
    pictures.close();
    await vi.waitFor(() => expect(closed.sort()).toEqual(['a', 'b', 'c', 'd', 'drawn']));
    vi.unstubAllGlobals();
  });

  it('SYN-U-175 draws a sparkline as lines inside its box, a value on its own as a dot', () => {
    const { stage } = setup();
    stage.show(scene(items([{ type: 'sparkline', device: 'd', property: 'measurement.value', w: 108, h: 42 }])));
    const look: LiveLook = {
      state: 'normal',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: false,
      visible: true,
      symbol: undefined,
      text: '7',
      noReading: false,
      trend: [
        [
          [0, 0],
          [0.5, 1],
        ],
        [[1, 0]],
      ],
    };
    stage.apply(new Map([['e0', look]]));
    const node = stage.konva.findOne<Konva.Group>('#e0');
    expect(node?.findOne<Konva.Line>('Line')?.points()).toEqual([4, 39, 54, 19]);
    expect(node?.findOne<Konva.Circle>('Circle')?.position()).toEqual({ x: 104, y: 39 });

    // Without a trend nothing of the earlier line stays.
    stage.apply(new Map([['e0', { ...look, trend: undefined }]]));
    expect(node?.findOne('Line')).toBeUndefined();
    stage.destroy();
  });

  it('SYN-U-343 fills a bar and a gauge as far as the reading goes, and leaves them empty without one', () => {
    const { stage } = setup();
    const of = { device: 'd', property: 'a.b', w: 108, h: 60 };
    stage.show(
      scene(
        items([
          { type: 'bar', ...of },
          { type: 'gauge', ...of },
        ]),
      ),
    );
    const look: LiveLook = {
      state: 'normal',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: false,
      visible: true,
      symbol: undefined,
      text: '25',
      noReading: false,
      level: { part: 0.25, colour: '#ff0000' },
    };
    const parts = (id: string, shape: string) => stage.konva.findOne<Konva.Group>(id)?.find<Konva.Shape>(shape) ?? [];
    const show = (now: LiveLook) =>
      stage.apply(
        new Map([
          ['e0', now],
          ['e1', now],
        ]),
      );
    show(look);
    // Its box, the whole way and what of it is reached.
    expect(parts('#e0', 'Rect').map((r) => r.width())).toEqual([108, 100, 25]);
    expect(parts('#e0', 'Rect')[2]?.fill()).toBe('#ff0000');
    expect(parts('#e1', 'Arc').map((a) => (a as Konva.Arc).angle())).toEqual([180, 45]);
    // From the left over the top.
    expect(parts('#e1', 'Arc').map((a) => a.rotation())).toEqual([180, 180]);

    show({ ...look, text: '—', noReading: true, level: undefined });
    expect(parts('#e0', 'Rect').map((r) => r.width())).toEqual([108, 100]);
    expect(parts('#e1', 'Arc').map((a) => (a as Konva.Arc).angle())).toEqual([180]);
    stage.destroy();
  });

  it('SYN-U-361 draws an icon as a picture, one it does not know as a mark, and the icon of a rule in place of the symbol', async () => {
    const asked: string[] = [];
    const picture = document.createElement('canvas');
    const pictures: Pictures = {
      hold: (path) => {
        asked.push(path);
        return { image: Promise.resolve(picture), release: () => undefined };
      },
      close: () => undefined,
    };
    const { stage } = setup(undefined, undefined, false, pictures);
    stage.show(
      scene(
        items([
          { type: 'icon', icon: 'flame', colour: '#ff0000', w: 40, h: 30 },
          { type: 'icon', icon: 'no-such-icon' },
          { type: 'device', device: 'd', symbol: 'ac.door', size: 40 },
        ]),
      ),
    );
    expect(asked[0]).toBe('icon:flame/#ff0000');
    expect(stage.konva.findOne<Konva.Group>('#e0')?.findOne('Image')?.size()).toEqual({ width: 40, height: 30 });
    expect(stage.konva.findOne<Konva.Group>('#e1')?.findOne('Ellipse')).toBeDefined();
    const look: LiveLook = {
      state: 'alarm',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: false,
      visible: true,
      symbol: 'ac.door',
      text: undefined,
      noReading: false,
    };
    asked.length = 0;
    stage.apply(new Map([['e2', { ...look, icon: 'door-open' }]]));
    // In the colour of the state, which its ring has too.
    const sign = 'icon:circle-alert/#000000|#000000|full';
    expect(asked).toEqual(['icon:door-open/#000000', sign]);
    await Promise.resolve();
    // Of the symbol nothing is left under it: the icon and the sign of the state.
    const seen = () => {
      const images = stage.konva.findOne<Konva.Group>('#e2')?.find<Konva.Image>('Image') ?? [];
      return images.filter((image) => image.visible()).length;
    };
    expect(seen()).toBe(2);
    stage.apply(new Map());
    expect(seen()).toBe(1);
    asked.length = 0;
    stage.apply(new Map([['e2', { ...look, icon: 'no-such-icon' }]]));
    expect(asked).toEqual(['/api/v1/symbols/ac.door/alarm.svg', sign]);
    await Promise.resolve();
    stage.destroy();
  });

  it('SYN-U-366 marks what is not in order by a sign, not by its colour alone, for a symbol and for the icon of a rule', () => {
    const asked: string[] = [];
    const pictures: Pictures = {
      hold: (path) => {
        asked.push(path);
        return { image: Promise.resolve(undefined), release: () => undefined };
      },
      close: () => undefined,
    };
    const { stage } = setup(undefined, undefined, false, pictures);
    stage.show(scene(items([{ type: 'device', device: 'd', symbol: 'ac.door', size: 40 }])));
    const signs = (state: LiveLook['state'], icon?: string) => {
      stage.apply(new Map());
      asked.length = 0;
      const look: LiveLook = {
        state,
        icon,
        fill: undefined,
        stroke: undefined,
        badge: undefined,
        blink: false,
        visible: true,
        symbol: 'ac.door',
        text: undefined,
        noReading: false,
      };
      stage.apply(new Map([['e0', look]]));
      return asked.slice(1).map((path) => path.split('/')[0]);
    };
    const dashed = () => stage.konva.findOne<Konva.Group>('#e0')?.find<Konva.Circle>('Circle').at(-1)?.dash();
    const troubled = ['alarm', 'fault', 'warning', 'maintenance', 'disabled', 'offline'] as const;
    for (const icon of [undefined, 'door-open']) {
      // Each one its own.
      expect(troubled.map((state) => signs(state, icon))).toEqual(
        ['circle-alert', 'octagon-x', 'triangle-alert', 'wrench', 'ban', 'power-off'].map((name) => [`icon:${name}`]),
      );
      expect(dashed()).toBeUndefined();
      expect([...signs('normal', icon), ...signs('normalActive', icon)]).toEqual([]);
      expect(signs('unknown', icon)).toEqual([]);
      expect(dashed()).toEqual([4, 3]);
    }
    stage.destroy();
  });

  it('SYN-U-368 keeps the sign of a state as large on the screen when the plan is seen from afar, up to its symbol', () => {
    const { stage } = setup();
    stage.show(scene(items([{ type: 'device', device: 'd', size: 40 }])));
    const look: LiveLook = {
      state: 'fault',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: false,
      visible: true,
      symbol: 'ac.door',
      text: undefined,
      noReading: false,
    };
    const side = () => {
      const sign = stage.konva.findOne<Konva.Group>('#e0')?.findOne<Konva.Image>('.sign');
      return Math.round((sign?.width() ?? 0) * (sign?.scaleX() ?? 0) * stage.konva.scaleX());
    };
    // The whole plan is seen at half its size.
    expect(stage.konva.scaleX()).toBe(0.5);
    stage.apply(new Map([['e0', look]]));
    expect(side()).toBe(16);
    stage.zoomBy(2);
    expect(side()).toBe(18);
    // It grows about its middle, which is on the ring (23 from the middle of the symbol).
    const sign = stage.konva.findOne<Konva.Image>('.sign');
    expect(Math.round(Math.hypot(sign?.x() ?? 0, sign?.y() ?? 0))).toBe(23);
    expect(sign?.offset()).toEqual({ x: 9, y: 9 });
    stage.zoomBy(0.25);
    expect(side()).toBe(10);
    stage.destroy();
  });

  it('SYN-U-344 turns the view of a camera to its azimuth: 0 is up, and it goes clockwise', () => {
    const { stage } = setup();
    stage.show(
      scene(
        items([
          { type: 'cameraCone', device: 'd', azimuth: 0, fov: 60 },
          { type: 'cameraCone', device: 'd', azimuth: 90, fov: 60 },
          { type: 'cameraCone', device: 'd', fov: 60 },
        ]),
      ),
    );
    const middle = (id: string) => {
      const wedge = stage.konva.findOne<Konva.Group>(id)?.findOne<Konva.Wedge>('Wedge');
      return (wedge?.rotation() ?? NaN) + (wedge?.angle() ?? NaN) / 2;
    };
    // An angle of the drawing is measured from the right.
    expect(['#e0', '#e1', '#e2'].map(middle)).toEqual([-90, 0, 0]);
    stage.destroy();
  });

  it('SYN-U-040 takes a click, a double click and no right click on an element that does something only', () => {
    const activated = vi.fn();
    const { stage } = setup(undefined, undefined, false, undefined, activated);
    stage.show(
      scene(
        items([
          { type: 'device', device: 'd' },
          { type: 'shape', shape: 'rect' },
        ]),
      ),
    );
    const node = required(stage.konva.findOne<Konva.Group>('.hit-e0'));
    node.fire('click', { evt: { button: 0 } });
    node.fire('click', { evt: { button: 2 } });
    node.fire('dbltap', { evt: {} });
    expect(activated.mock.calls.map(([item, double]) => [(item as DrawItem).id, double])).toEqual([
      ['e0', false],
      ['e0', true],
    ]);
    expect(node.findOne('.hit')?.listening()).toBe(true);
    expect(stage.konva.findOne('.hit-e1')).toBeUndefined();
    stage.destroy();
  });

  it('SYN-U-180 gives a symbol the colours of the theme, which a picture cannot read from the page', async () => {
    const sources: string[] = [];
    vi.stubGlobal(
      'Image',
      class {
        set src(value: string) {
          sources.push(decodeURIComponent(value.slice(value.indexOf(',') + 1)));
        }
        decode() {
          return Promise.resolve();
        }
      },
    );
    const download = vi.fn(() =>
      Promise.resolve({ blob: new Blob(['<svg stroke="var(--wp-state-normal)"/>'], { type: 'image/svg+xml' }) }),
    );
    let colour = '#00ff00';
    const pictures = createPictures({ download } as unknown as ApiClient, undefined, () => colour);
    await pictures.hold('a.svg', true).image;
    await pictures.hold('a.svg', true).image;
    colour = '#006600';
    await pictures.hold('a.svg', true).image;
    expect(sources).toEqual(['<svg stroke="#00ff00"/>', '<svg stroke="#006600"/>']);
    vi.unstubAllGlobals();
  });

  it('SYN-U-032 draws again only the items whose look changed', () => {
    const { stage, asked } = setup();
    const all = items([
      { type: 'device', device: 'd' },
      { type: 'device', device: 'e' },
    ]);
    stage.show(scene(all));
    const look: LiveLook = {
      state: 'normal',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: false,
      visible: true,
      symbol: 'ac.door',
      text: undefined,
      noReading: false,
    };
    const looks = new Map([
      ['e0', look],
      ['e1', look],
    ]);
    expect(stage.apply(looks)).toBe(2);
    expect(stage.apply(new Map(looks))).toBe(0);
    expect(stage.apply(new Map([...looks, ['e1', { ...look, state: 'alarm' }]]))).toBe(1);
    expect(asked).toEqual(['/api/v1/symbols/ac.door/normal.svg', '/api/v1/symbols/ac.door/alarm.svg']);

    stage.apply(new Map([['e0', { ...look, visible: false }]]));
    expect(stage.konva.findOne('#e0')?.visible()).toBe(false);
    stage.destroy();
  });

  it('SYN-U-033 blinks by opacity, or with a thick outline for who asks for less motion', () => {
    const look: LiveLook = {
      state: 'alarm',
      fill: undefined,
      stroke: undefined,
      badge: undefined,
      blink: true,
      visible: true,
      symbol: undefined,
      text: undefined,
      noReading: false,
    };
    const ring = (reducedMotion: boolean) => {
      const { stage } = setup({ width: 800, height: 600 }, undefined, reducedMotion);
      stage.show(scene(items([{ type: 'device', device: 'd' }])));
      stage.apply(new Map([['e0', look]]));
      const node = stage.konva.findOne('#e0') as unknown as { find: (s: string) => { strokeWidth: () => number }[] };
      const width = node.find('Circle').at(-1)?.strokeWidth();
      stage.destroy();
      return width;
    };
    expect(ring(false)).toBe(3);
    expect(ring(true)).toBe(6);
  });

  it('SYN-U-163 takes back what a look changed, and draws a value without a current reading dashed', () => {
    const { stage } = setup();
    stage.show(scene(items([{ type: 'value', device: 'd', property: 'a.b' }])));
    const box = () =>
      stage.konva.findOne('#e0') as unknown as { findOne: (s: string) => { getAttr: (n: string) => unknown } };
    const attr = (shape: string, name: string) => box().findOne(shape).getAttr(name);
    const stroke = attr('Rect', 'stroke');
    const look: LiveLook = {
      state: 'normal',
      fill: '#ff0000',
      stroke: '#00ff00',
      badge: undefined,
      blink: false,
      visible: true,
      symbol: undefined,
      text: '21',
      noReading: false,
    };
    stage.apply(new Map([['e0', look]]));
    expect([attr('Rect', 'fill'), attr('Text', 'text')]).toEqual(['#ff0000', '21']);

    stage.apply(new Map([['e0', { ...look, fill: undefined, stroke: undefined, text: '—', noReading: true }]]));
    expect([attr('Rect', 'stroke'), attr('Text', 'text'), attr('Rect', 'dash')]).toEqual([stroke, '—', [4, 3]]);
    expect(attr('Rect', 'fill')).not.toBe('#ff0000');

    stage.apply(new Map());
    expect([attr('Text', 'text'), attr('Rect', 'dash') ?? []]).toEqual(['—', []]);
    stage.destroy();
  });

  const marked = (stage: ReturnType<typeof setup>['stage']) =>
    (stage.konva.findOne('#e0') as unknown as { findOne: (s: string) => { visible: () => boolean } }).findOne('Text');
  const alarmed: LiveLook = {
    state: 'alarm',
    fill: undefined,
    stroke: undefined,
    badge: undefined,
    blink: false,
    visible: true,
    symbol: 'ac.door',
    text: undefined,
    noReading: false,
  };

  it('SYN-U-168 draws no placeholder under a symbol that arrived, and brings it back with the look gone', async () => {
    const { stage } = setup(undefined, undefined, false, arriving);
    stage.show(scene(items([{ type: 'device', device: 'd' }])));
    expect(marked(stage).visible()).toBe(true);

    stage.apply(new Map([['e0', alarmed]]));
    await vi.waitFor(() => expect(marked(stage).visible()).toBe(false));
    // Without a symbol to draw, the question mark is there again.
    stage.apply(new Map([['e0', { ...alarmed, symbol: undefined }]]));
    expect(marked(stage).visible()).toBe(true);
    stage.destroy();
  });

  it('SYN-U-170 keeps the placeholder while the picture of a symbol has not come, and when it never does', async () => {
    const { stage, asked } = setup();
    stage.show(scene(items([{ type: 'device', device: 'd' }])));
    stage.apply(new Map([['e0', alarmed]]));
    expect(marked(stage).visible()).toBe(true);

    await vi.waitFor(() => expect(asked).toEqual(['/api/v1/symbols/ac.door/alarm.svg']));
    await new Promise((settled) => setTimeout(settled, 0));
    expect(marked(stage).visible()).toBe(true);
    stage.destroy();
  });
});
