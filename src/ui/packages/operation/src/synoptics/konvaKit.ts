import type Konva from 'konva';

/** Konva takes a setting or none, never `undefined`. */
export function set<T extends object>(config: T): { [K in keyof T]: Exclude<T[K], undefined> } {
  return Object.fromEntries(Object.entries(config).filter(([, v]) => v !== undefined)) as {
    [K in keyof T]: Exclude<T[K], undefined>;
  };
}

/** Thousands of shapes: none needs the second canvas of a perfect draw, or a shadow for its outline. */
export const lighten = (shape: Konva.Shape) => {
  shape.perfectDrawEnabled(false);
  shape.shadowForStrokeEnabled(false);
  // Nothing is picked by its shape, so no second drawing for the pointer. The part that brings the click on a device
  // (T6.02, interaction) turns picking on again for one invisible hit area per symbol.
  shape.listening(false);
};
