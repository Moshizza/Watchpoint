/** Which stream a tile asks for (spec VID §8): the small one for a small picture. */
export type StreamProfile = 'main' | 'sub';

/** From this many pixels on the picture is worth the main stream. */
export const mainFrom = 640 * 360;
/** A tile that shows the main stream keeps it until it is clearly smaller: a border that is moved does not switch to and fro. */
export const backBelow = 0.8 * mainFrom;

/** The stream for a picture of this many pixels; `zoom` counts, because it shows a part of the picture larger. */
export function profileFor(area: number, zoom: number, current: StreamProfile | undefined): StreamProfile {
  const pixels = area * zoom * zoom;
  return pixels >= (current === 'main' ? backBelow : mainFrom) ? 'main' : 'sub';
}
