/** Digital zoom: the part of the picture a tile shows, in fractions of the picture (spec VID §8). Left is left in every language. */
export interface View {
  scale: number;
  left: number;
  top: number;
}

export const wholeView: View = { scale: 1, left: 0, top: 0 };
export const maxZoom = 8;

const within = (value: number, scale: number) => Math.min(Math.max(value, 0), 1 - 1 / scale);

/** Zooms so that the point (`x`, `y`: fractions of the tile) stays where it is. */
export function zoomAt(view: View, x: number, y: number, factor: number): View {
  const scale = Math.min(Math.max(view.scale * factor, 1), maxZoom);
  return {
    scale,
    left: within(view.left + x / view.scale - x / scale, scale),
    top: within(view.top + y / view.scale - y / scale, scale),
  };
}

/** Moves the picture under the tile, in fractions of the tile. */
export const pan = (view: View, dx: number, dy: number): View => ({
  scale: view.scale,
  left: within(view.left - dx / view.scale, view.scale),
  top: within(view.top - dy / view.scale, view.scale),
});

const percent = (value: number) => `${(value * 100).toFixed(3)}%`;

export const transformOf = (view: View): string =>
  view.scale === 1
    ? 'none'
    : `scale(${view.scale.toFixed(4)}) translate(${percent(-view.left)}, ${percent(-view.top)})`;
