/** A tiled background (`GET /synoptics/tiles/{fileId}`): level 0 is the whole picture in one tile, the last is full size. */
export interface Pyramid {
  readonly width: number;
  readonly height: number;
  readonly tileSize: number;
  readonly levels: number;
}

export interface Tile {
  readonly z: number;
  readonly x: number;
  readonly y: number;
  /** Where it lies, in pixels of the full picture. */
  readonly left: number;
  readonly top: number;
  readonly width: number;
  readonly height: number;
}

const factor = (p: Pyramid, level: number) => 2 ** (p.levels - 1 - level);

/** The coarsest level that still has a pixel for every pixel of the screen. */
export function levelFor(p: Pyramid, screenPerPicturePixel: number): number {
  for (let level = 0; level < p.levels - 1; level += 1) {
    if (1 / factor(p, level) >= screenPerPicturePixel) {
      return level;
    }
  }
  return p.levels - 1;
}

/** The tiles of a level that touch a rectangle of the full picture. */
export function tilesIn(
  p: Pyramid,
  level: number,
  view: { readonly left: number; readonly top: number; readonly right: number; readonly bottom: number },
): Tile[] {
  const covered = p.tileSize * factor(p, level);
  const columns = Math.ceil(p.width / covered);
  const rows = Math.ceil(p.height / covered);
  const tiles: Tile[] = [];
  for (
    let y = Math.max(0, Math.floor(view.top / covered));
    y < Math.min(rows, Math.ceil(view.bottom / covered));
    y += 1
  ) {
    for (
      let x = Math.max(0, Math.floor(view.left / covered));
      x < Math.min(columns, Math.ceil(view.right / covered));
      x += 1
    ) {
      const left = x * covered;
      const top = y * covered;
      tiles.push({
        z: level,
        x,
        y,
        left,
        top,
        width: Math.min(covered, p.width - left),
        height: Math.min(covered, p.height - top),
      });
    }
  }
  return tiles;
}
