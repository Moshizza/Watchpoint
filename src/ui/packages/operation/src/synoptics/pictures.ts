import type { ApiClient } from '@watchpoint/api-client';

/** Pictures nobody draws are kept up to this many, the last used first. */
export const idleLimit = 200;

export interface Held {
  readonly image: Promise<CanvasImageSource | undefined>;
  /** The picture is not drawn any more. */
  release(): void;
}

/**
 * Pictures of a plan, fetched with the caller's token and shown as pictures only: an SVG is never put into the page.
 * A picture that cannot be had is `undefined`; the drawing goes on without it. A picture is kept while somebody draws
 * it, and a limited number after that; the memory of a bitmap is given back when it goes.
 */
export function createPictures(api: ApiClient, limit = idleLimit) {
  interface Entry {
    readonly image: Promise<CanvasImageSource | undefined>;
    drawn: number;
  }
  const kept = new Map<string, Entry>();
  /** The paths nobody draws, the longest unused first. */
  const idle = new Set<string>();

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

  const drop = (path: string) => {
    const entry = kept.get(path);
    kept.delete(path);
    idle.delete(path);
    void entry?.image.then((image) => {
      if (image !== undefined && 'close' in image) {
        image.close();
      }
    });
  };

  return {
    hold(path: string, vector = false): Held {
      let entry = kept.get(path);
      if (entry === undefined) {
        const created: Entry = { image: load(path, vector), drawn: 0 };
        entry = created;
        kept.set(path, created);
        // Asked again when it is needed again.
        void created.image.then((found) => {
          if (found === undefined && kept.get(path) === created) {
            drop(path);
          }
        });
      }
      const held = entry;
      held.drawn += 1;
      idle.delete(path);
      let released = false;
      return {
        image: held.image,
        release() {
          if (released || kept.get(path) !== held) {
            return;
          }
          released = true;
          held.drawn -= 1;
          if (held.drawn === 0) {
            idle.add(path);
            for (const oldest of idle) {
              if (idle.size <= limit) {
                break;
              }
              drop(oldest);
            }
          }
        },
      };
    },
    close() {
      [...kept.keys()].forEach(drop);
    },
  };
}

export type Pictures = ReturnType<typeof createPictures>;

export const filePath = (file: string) => `/api/v1/files/${encodeURIComponent(file)}/content`;
export const symbolPath = (symbol: string, state: string) =>
  `/api/v1/symbols/${encodeURIComponent(symbol)}/${state}.svg`;
export const tilePath = (file: string, z: number, x: number, y: number) =>
  `/api/v1/synoptics/tiles/${encodeURIComponent(file)}/${String(z)}/${String(x)}/${String(y)}.png`;
