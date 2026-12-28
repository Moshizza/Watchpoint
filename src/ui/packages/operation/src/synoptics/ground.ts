import Konva from 'konva';
import type { Background } from './stage.ts';

/**
 * The white sheet under a picture that has no ground of its own (`background.ground`, spec SYN §9.3): fully white in
 * every theme, however faint the picture is, since the colours on it are chosen for white.
 */
export const groundOf = (
  background: Background | undefined,
  size: { readonly width: number; readonly height: number },
): Konva.Rect | undefined =>
  background?.light === true
    ? new Konva.Rect({
        name: 'ground',
        x: 0,
        y: 0,
        width: size.width,
        height: size.height,
        fill: '#ffffff',
      })
    : undefined;
