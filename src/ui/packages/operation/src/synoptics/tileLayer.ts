import type Konva from 'konva';
import type { PictureNodes } from './pictureNodes.ts';
import { tilePath } from './pictures.ts';
import type { Background } from './stage.ts';
import { levelFor, tilesIn } from './tiles.ts';

/** The tiles of a plan's background picture. */
export function createTileLayer(layer: Konva.Layer, pictures: PictureNodes) {
  const tiles = new Map<string, Konva.Image>();

  /** Loads the tiles of what is now seen of a plan of the size given, and drops the others. */
  const load = (
    of: { readonly width: number; readonly height: number },
    from: Extract<Background, { kind: 'tiles' }>,
    seen: { left: number; top: number; right: number; bottom: number; scale: number },
  ) => {
    const { pyramid, file } = from;
    const sx = of.width / pyramid.width;
    const sy = of.height / pyramid.height;
    const level = levelFor(pyramid, seen.scale * sx * window.devicePixelRatio);
    const rect = { left: seen.left / sx, top: seen.top / sy, right: seen.right / sx, bottom: seen.bottom / sy };
    // The one tile of the whole picture stays underneath, so that nothing is blank while the finer ones load.
    const wanted = [...tilesIn(pyramid, 0, rect), ...(level === 0 ? [] : tilesIn(pyramid, level, rect))];
    const keys = new Set(wanted.map((t) => `${String(t.z)}/${String(t.x)}/${String(t.y)}`));
    for (const [key, node] of tiles) {
      if (!keys.has(key)) {
        pictures.release(node);
        node.destroy();
        tiles.delete(key);
      }
    }
    for (const tile of wanted) {
      const key = `${String(tile.z)}/${String(tile.x)}/${String(tile.y)}`;
      if (!tiles.has(key)) {
        const node = pictures.node(tilePath(file, tile.z, tile.x, tile.y), {
          x: tile.left * sx,
          y: tile.top * sy,
          width: tile.width * sx,
          height: tile.height * sy,
        });
        node.opacity(from.opacity);
        layer.add(node);
        if (tile.z === 0) {
          // Under the finer ones only: what the layer has below them, as the sheet of the editor, stays there.
          const lowest = Math.min(node.zIndex(), ...[...tiles.values()].map((other) => other.zIndex()));
          node.zIndex(lowest);
        }
        tiles.set(key, node);
      }
    }
    layer.batchDraw();
  };

  return { load, clear: () => tiles.clear() };
}
