import type { ApiClient } from '@watchpoint/api-client';

/**
 * Pictures of a plan, fetched with the caller's token and shown as pictures only: an SVG is never put into the page.
 * A picture that cannot be had is `undefined`; the drawing goes on without it.
 */
export function createPictures(api: ApiClient) {
  const kept = new Map<string, Promise<CanvasImageSource | undefined>>();

  const svg = async (blob: Blob) => {
    const image = new Image();
    image.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(await blob.text())}`;
    await image.decode();
    return image;
  };

  const load = async (path: string, vector: boolean): Promise<CanvasImageSource | undefined> => {
    try {
      const { blob } = await api.download('GET', path);
      return vector || blob.type === 'image/svg+xml' ? await svg(blob) : await createImageBitmap(blob);
    } catch {
      return undefined;
    }
  };

  return (path: string, vector = false): Promise<CanvasImageSource | undefined> => {
    let picture = kept.get(path);
    if (picture === undefined) {
      picture = load(path, vector);
      kept.set(path, picture);
      // Asked again when it is needed again.
      void picture.then((found) => {
        if (found === undefined) {
          kept.delete(path);
        }
      });
    }
    return picture;
  };
}

export type Pictures = ReturnType<typeof createPictures>;

export const filePath = (file: string) => `/api/v1/files/${encodeURIComponent(file)}/content`;
export const symbolPath = (symbol: string, state: string) =>
  `/api/v1/symbols/${encodeURIComponent(symbol)}/${state}.svg`;
export const tilePath = (file: string, z: number, x: number, y: number) =>
  `/api/v1/synoptics/tiles/${encodeURIComponent(file)}/${String(z)}/${String(x)}/${String(y)}.png`;
