import Konva from 'konva';
import type { Pictures } from './pictures.ts';

/** The pictures of one stage: each held for its node, and forgotten when the plan is drawn anew. */
export function createPictureNodes(pictures: Pictures) {
  let generation = 0;
  const held = new Map<Konva.Image, () => void>();

  /** Says later whether the drawing asked for now is still the one on the screen. */
  const drawing = () => {
    const asked = generation;
    return () => asked === generation;
  };

  const node = (path: string, box: { x: number; y: number; width: number; height: number }, vector = false) => {
    const image = new Konva.Image({ ...box, image: undefined });
    const current = drawing();
    const picture = pictures.hold(path, vector);
    held.set(image, () => {
      picture.release();
    });
    void picture.image.then((found) => {
      if (current() && found !== undefined) {
        image.image(found);
        image.getLayer()?.batchDraw();
      }
    });
    return image;
  };

  const release = (image: Konva.Image) => {
    held.get(image)?.();
    held.delete(image);
  };

  /** Releases every picture; what still comes is not shown any more. */
  const reset = () => {
    generation += 1;
    held.forEach((free) => {
      free();
    });
    held.clear();
  };

  return { node, release, reset, drawing, hold: pictures.hold };
}

export type PictureNodes = ReturnType<typeof createPictureNodes>;
