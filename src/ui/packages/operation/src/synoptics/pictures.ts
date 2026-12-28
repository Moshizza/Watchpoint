import type { ApiClient } from '@watchpoint/api-client';
import { iconSource, isIconPath, isSignPath } from './icons.ts';

/** Pictures nobody draws are kept up to this many, the last used first. */
export const idleLimit = 200;

export interface Held {
  readonly image: Promise<CanvasImageSource | undefined>;
  /** The picture is not drawn any more. */
  release(): void;
}

/** An SVG as a picture: what is in it runs nothing and loads nothing. */
async function drawing(source: string): Promise<HTMLImageElement> {
  const image = new Image();
  image.src = `data:image/svg+xml;charset=utf-8,${encodeURIComponent(source)}`;
  await image.decode();
  return image;
}

/** A drawing as pixels: a sign is small and there on many symbols, and drawing its lines each time takes far longer. */
function flat(image: HTMLImageElement): HTMLCanvasElement {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 64;
  canvas.getContext('2d')?.drawImage(image, 0, 0, canvas.width, canvas.height);
  return canvas;
}

/** How wide and high a picture is, in its own measure; throws for one that cannot be shown. */
export async function pictureSize(blob: Blob): Promise<{ readonly width: number; readonly height: number }> {
  if (blob.type === 'image/svg+xml') {
    const { naturalWidth, naturalHeight } = await drawing(await blob.text());
    return { width: naturalWidth, height: naturalHeight };
  }
  const bitmap = await createImageBitmap(blob);
  const { width, height } = bitmap;
  bitmap.close();
  return { width, height };
}

/**
 * Pictures of a plan, fetched with the caller's token and shown as pictures only: an SVG is never put into the page.
 * A picture that cannot be had is `undefined`; the drawing goes on without it. A picture is kept while somebody draws
 * it, and a limited number after that; the memory of a bitmap is given back when it goes.
 */
export function createPictures(
  api: ApiClient,
  limit = idleLimit,
  /** The value the page gives a CSS variable: the standard symbols take their colours from such. */
  variable: (name: string) => string = () => '',
) {
  interface Entry {
    readonly image: Promise<CanvasImageSource | undefined>;
    drawn: number;
  }
  const kept = new Map<string, Entry>();
  /** The paths nobody draws, the longest unused first. */
  const idle = new Set<string>();

  const svg = async (blob: Blob) => {
    // A picture does not see the page's variables: without their values its lines would not be drawn at all.
    const source = (await blob.text()).replace(
      /var\((--[a-z0-9-]+)\)/g,
      (_, name: string) => variable(name) || '#888888',
    );
    return drawing(source);
  };

  const load = async (path: string, vector: boolean): Promise<CanvasImageSource | undefined> => {
    try {
      if (isIconPath(path)) {
        // A plan asks while React draws the page, and React draws nothing else before it has done so.
        await Promise.resolve();
        const icon = await drawing(iconSource(path) ?? '');
        return isSignPath(path) ? flat(icon) : icon;
      }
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
      // A picture of another theme is another picture.
      const key = vector ? `${path} ${variable('--wp-state-normal')} ${variable('--wp-surface')}` : path;
      let entry = kept.get(key);
      if (entry === undefined) {
        const created: Entry = { image: load(path, vector), drawn: 0 };
        entry = created;
        kept.set(key, created);
        // Asked again when it is needed again.
        void created.image.then((found) => {
          if (found === undefined && kept.get(key) === created) {
            drop(key);
          }
        });
      }
      const held = entry;
      held.drawn += 1;
      idle.delete(key);
      let released = false;
      return {
        image: held.image,
        release() {
          if (released || kept.get(key) !== held) {
            return;
          }
          released = true;
          held.drawn -= 1;
          if (held.drawn === 0) {
            idle.add(key);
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
