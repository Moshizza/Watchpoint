// @vitest-environment happy-dom
import 'vitest-canvas-mock';
import type { ApiClient } from '@watchpoint/api-client';
import { describe, expect, it, vi } from 'vitest';
import { readPlan } from './document.ts';
import { drawList, type DrawItem } from './drawList.ts';
import { createPictures } from './pictures.ts';
import { createPlanStage, type Scene } from './stage.ts';
import { levelFor, tilesIn } from './tiles.ts';

function required<T>(value: T | undefined): T {
  if (value === undefined) {
    throw new Error('missing');
  }
  return value;
}

const options = { culture: 'en', words: { deleted: 'gone', unavailable: 'later', broken: 'broken' } };

function setup() {
  const container = document.createElement('div');
  Object.defineProperty(container, 'clientWidth', { value: 800 });
  Object.defineProperty(container, 'clientHeight', { value: 600 });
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
    pictures: createPictures(api),
    rtl: false,
    colour: () => '#000',
    onBroken: broken,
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
});
