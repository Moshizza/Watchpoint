/** A place in the picture, in fractions of it; `inside`: not on the black beside it. */
export interface Point {
  readonly x: number;
  readonly y: number;
  readonly inside: boolean;
}

interface Box {
  readonly left: number;
  readonly top: number;
  readonly width: number;
  readonly height: number;
}

/** A smaller part is a hand that shook in a click. */
const smallest = 0.02;

/** Where the picture is in its element (`object-fit: contain`): there is black beside or above it. */
export function pictureBox(element: Box, video: { videoWidth: number; videoHeight: number }): Box {
  if (video.videoWidth === 0 || video.videoHeight === 0) {
    return element;
  }
  const scale = Math.min(element.width / video.videoWidth, element.height / video.videoHeight);
  const [width, height] = [video.videoWidth * scale, video.videoHeight * scale];
  return {
    left: element.left + (element.width - width) / 2,
    top: element.top + (element.height - height) / 2,
    width,
    height,
  };
}

export function pointIn(
  element: Box,
  video: { videoWidth: number; videoHeight: number },
  event: { clientX: number; clientY: number },
): Point | undefined {
  const { left, top, width, height } = pictureBox(element, video);
  if (width === 0 || height === 0) {
    return undefined;
  }
  const [x, y] = [(event.clientX - left) / width, (event.clientY - top) / height];
  const within = (value: number) => Math.min(Math.max(value, 0), 1);
  return { x: within(x), y: within(y), inside: x >= 0 && x <= 1 && y >= 0 && y <= 1 };
}

/** The part between two corners; undefined when it is no more than a click. */
export function areaOf(a: Point, b: Point): { x: number; y: number; width: number; height: number } | undefined {
  const [width, height] = [Math.abs(a.x - b.x), Math.abs(a.y - b.y)];
  return width < smallest || height < smallest
    ? undefined
    : { x: Math.min(a.x, b.x), y: Math.min(a.y, b.y), width, height };
}
