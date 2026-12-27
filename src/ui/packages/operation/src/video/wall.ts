/** The tiles of a wall and what is in them (spec VID §8), without React. */

export type StreamChoice = 'auto' | 'main' | 'sub';

export interface WallTile {
  camera: string;
  stream: StreamChoice;
}

export const shapeIds = ['1', '2x2', '3x3', '4x4', '1+5', '1+7', 'custom'] as const;
export type ShapeId = (typeof shapeIds)[number];

export interface Wall {
  shape: ShapeId;
  /** Of the shape `custom`. */
  columns: number;
  rows: number;
  /** By tile; those behind the last tile of the shape come back with a larger one. */
  tiles: (WallTile | null)[];
}

export interface SavedWall extends Wall {
  id: string;
  name: string;
}

export const maxColumns = 6;
export const maxRows = 5;
/** One person has at most 32 streams (`Video:MaxStreamsPerUser`). */
export const maxTiles = maxColumns * maxRows;

export interface Grid {
  columns: number;
  rows: number;
  /** The first tile is this many columns wide and rows high. */
  first: number;
  count: number;
}

const even = (columns: number, rows: number): Grid => ({ columns, rows, first: 1, count: columns * rows });

export function gridOf(wall: Pick<Wall, 'shape' | 'columns' | 'rows'>): Grid {
  switch (wall.shape) {
    case '1':
      return even(1, 1);
    case '2x2':
      return even(2, 2);
    case '3x3':
      return even(3, 3);
    case '4x4':
      return even(4, 4);
    case '1+5':
      return { columns: 3, rows: 3, first: 2, count: 6 };
    case '1+7':
      return { columns: 4, rows: 4, first: 3, count: 8 };
    case 'custom':
      return even(wall.columns, wall.rows);
  }
}

export const emptyWall: Wall = { shape: '2x2', columns: 5, rows: 3, tiles: [] };

export const shownTiles = (wall: Wall): (WallTile | null)[] =>
  Array.from({ length: gridOf(wall).count }, (_, index) => wall.tiles[index] ?? null);

export function setTile(wall: Wall, index: number, tile: WallTile | null): Wall {
  const tiles = Array.from({ length: Math.max(wall.tiles.length, index + 1) }, (_, at) => wall.tiles[at] ?? null);
  tiles[index] = tile;
  return { ...wall, tiles };
}

/** Puts cameras on the wall: the first into the tile, in place of what is there, the others into the next free ones. */
export function placeCameras(wall: Wall, index: number, cameras: readonly string[]): Wall {
  const { count } = gridOf(wall);
  let next = wall;
  let at = index;
  for (const camera of cameras) {
    if (at >= count) {
      break;
    }
    next = setTile(next, at, { camera, stream: 'auto' });
    do {
      at += 1;
    } while (at < count && next.tiles[at]);
  }
  return next;
}

export const swapTiles = (wall: Wall, from: number, to: number): Wall =>
  setTile(setTile(wall, to, wall.tiles[from] ?? null), from, wall.tiles[to] ?? null);

const whole = (value: unknown, most: number, otherwise: number): number =>
  typeof value === 'number' && Number.isInteger(value) && value >= 1 && value <= most ? value : otherwise;

/** Reads what was stored: an older version or a hand may have written it. */
export function readWall(stored: unknown): Wall {
  if (typeof stored !== 'object' || stored === null) {
    return emptyWall;
  }
  const from = stored as Partial<Record<keyof Wall, unknown>>;
  const tiles = Array.isArray(from.tiles) ? (from.tiles as unknown[]).slice(0, maxTiles) : [];
  return {
    shape: shapeIds.find((id) => id === from.shape) ?? emptyWall.shape,
    columns: whole(from.columns, maxColumns, emptyWall.columns),
    rows: whole(from.rows, maxRows, emptyWall.rows),
    tiles: tiles.map((tile) => {
      const { camera, stream } = (tile ?? {}) as Partial<WallTile>;
      return typeof camera === 'string'
        ? { camera, stream: stream === 'main' || stream === 'sub' ? stream : 'auto' }
        : null;
    }),
  };
}

export function readSaved(stored: unknown): SavedWall[] {
  return (Array.isArray(stored) ? (stored as unknown[]) : []).flatMap((entry) => {
    const { id, name } = (entry ?? {}) as Partial<SavedWall>;
    return typeof id === 'string' && typeof name === 'string' ? [{ ...readWall(entry), id, name }] : [];
  });
}
