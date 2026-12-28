import { describe, expect, it } from 'vitest';
import { backBelow, mainFrom, profileFor } from './profile.ts';
import {
  emptyWall,
  gridOf,
  maxTiles,
  placeCameras,
  readSaved,
  readWall,
  shapeIds,
  shownTiles,
  swapTiles,
} from './wall.ts';
import { maxZoom, pan, transformOf, wholeView, zoomAt } from './zoom.ts';

describe('VID-U-039 the stream follows the size', () => {
  it('VID-U-039 a small picture has the small stream, and a border that is moved does not switch to and fro', () => {
    expect(profileFor(mainFrom - 1, 1, undefined)).toBe('sub');
    expect(profileFor(mainFrom, 1, undefined)).toBe('main');
    // Between the two borders it stays what it is.
    expect(profileFor(mainFrom - 1, 1, 'sub')).toBe('sub');
    expect(profileFor(mainFrom - 1, 1, 'main')).toBe('main');
    expect(profileFor(backBelow - 1, 1, 'main')).toBe('sub');
    // Zoomed in, a part of the picture is as large as a large picture.
    expect(profileFor(mainFrom / 4, 2, 'sub')).toBe('main');
  });
});

describe('VID-U-040 the wall', () => {
  it('VID-U-040 every shape fills its grid, and none has more tiles than a person has streams', () => {
    for (const shape of shapeIds) {
      const grid = gridOf({ shape, columns: 6, rows: 5 });
      expect(grid.first ** 2 + grid.count - 1, shape).toBe(grid.columns * grid.rows);
      expect(grid.count).toBeLessThanOrEqual(maxTiles);
    }
    expect(maxTiles).toBeLessThanOrEqual(32);
  });

  it('VID-U-040 cameras behind the last tile come back with a larger shape', () => {
    const wall = placeCameras(emptyWall, 0, ['a', 'b', 'c']);
    const one = { ...wall, shape: '1' as const };
    expect(shownTiles(one).map((t) => t?.camera)).toEqual(['a']);
    expect(shownTiles({ ...one, shape: '2x2' }).map((t) => t?.camera)).toEqual(['a', 'b', 'c', undefined]);
  });

  it('VID-U-040 what was stored by another version or by hand is read as far as it makes sense', () => {
    expect(readWall('x')).toEqual(emptyWall);
    expect(
      readWall({ shape: '9x9', columns: 700, rows: 2.5, tiles: [null, { camera: 7 }, { camera: 'a', stream: 'x' }] }),
    ).toEqual({
      ...emptyWall,
      tiles: [null, null, { camera: 'a', stream: 'auto' }],
    });
    expect(readSaved([{ id: 'l', name: 'Quay' }, { id: 7 }, null])).toEqual([{ ...emptyWall, id: 'l', name: 'Quay' }]);
    expect(readSaved({})).toEqual([]);
  });
});

describe('VID-U-041 cameras in tiles', () => {
  it('VID-U-041 the first takes the tile, the others the next free ones; two tiles change places', () => {
    const wall = placeCameras(placeCameras(emptyWall, 1, ['a']), 0, ['b', 'c', 'd', 'e']);
    expect(shownTiles(wall).map((t) => t?.camera)).toEqual(['b', 'a', 'c', 'd']);
    expect(shownTiles(swapTiles(wall, 0, 3)).map((t) => t?.camera)).toEqual(['d', 'a', 'c', 'b']);
    expect(shownTiles(swapTiles(placeCameras(emptyWall, 0, ['a']), 0, 3)).map((t) => t?.camera)).toEqual([
      undefined,
      undefined,
      undefined,
      'a',
    ]);
  });
});

describe('VID-U-042 digital zoom', () => {
  it('VID-U-042 the point under the pointer stays, and the picture never leaves the tile', () => {
    const view = zoomAt(wholeView, 0.75, 0.5, 2);
    expect(view).toEqual({ scale: 2, left: 0.375, top: 0.25 });
    expect(view.left + 0.75 / view.scale).toBeCloseTo(0.75);
    expect(transformOf(view)).toBe('scale(2.0000) translate(-37.500%, -25.000%)');
    expect(pan(view, -5, 5)).toEqual({ scale: 2, left: 0.5, top: 0 });
    expect(zoomAt(view, 0, 0, 100).scale).toBe(maxZoom);
    expect(zoomAt(view, 0, 0, 0.01)).toEqual(wholeView);
    expect(transformOf(wholeView)).toBe('none');
  });
});
