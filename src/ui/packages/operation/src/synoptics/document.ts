import { migrate } from './migrations.ts';

/** A text in the languages a plan has. */
export type Text = Readonly<Partial<Record<string, string>>>;

export type Point = readonly [number, number];

/** The fields of a document that are read; a mapped type, so that each is written as a property. */
type Field =
  | 'appearance'
  | 'arguments'
  | 'automation'
  | 'azimuth'
  | 'align'
  | 'background'
  | 'backgroundMissing'
  | 'ground'
  | 'canvas'
  | 'children'
  | 'colour'
  | 'command'
  | 'definition'
  | 'device'
  | 'devices'
  | 'elements'
  | 'en'
  | 'file'
  | 'filter'
  | 'group'
  | 'series'
  | 'fill'
  | 'fontSize'
  | 'fov'
  | 'suffix'
  | 'property'
  | 'prefix'
  | 'format'
  | 'h'
  | 'height'
  | 'icon'
  | 'id'
  | 'kind'
  | 'label'
  | 'labelsFrom'
  | 'layer'
  | 'layers'
  | 'librarySymbols'
  | 'location'
  | 'lod'
  | 'max'
  | 'maxZoom'
  | 'onClick'
  | 'url'
  | 'target'
  | 'thresholds'
  | 'confirm'
  | 'min'
  | 'window'
  | 'minZoom'
  | 'name'
  | 'opacity'
  | 'parameters'
  | 'points'
  | 'range'
  | 'rotation'
  | 'scale'
  | 'schemaVersion'
  | 'settings'
  | 'shape'
  | 'showLabel'
  | 'size'
  | 'smartSymbols'
  | 'stroke'
  | 'strokeWidth'
  | 'symbol'
  | 'symbolsFrom'
  | 'text'
  | 'type'
  | 'visible'
  | 'visibleWhen'
  | 'w'
  | 'weight'
  | 'widget'
  | 'width'
  | 'x'
  | 'y';

/** A JSON object of a document, as written: each reader takes what it knows, with the guards below. */
export type Fields = Readonly<Partial<Record<Field, unknown>>>;

export type RawElement = Fields & {
  readonly id: string;
  readonly type: string;
  readonly layer: string;
};

export interface Layer {
  readonly id: string;
  readonly name: Text;
  readonly visible: boolean;
  readonly minZoom: number;
  readonly maxZoom: number;
}

export interface Plan {
  readonly id: string;
  readonly kind: string;
  readonly name: Text;
  readonly location: string | undefined;
  readonly width: number;
  readonly height: number;
  readonly background:
    { readonly file: string; readonly kind: string; readonly opacity: number; readonly light: boolean } | undefined;
  readonly backgroundMissing: boolean;
  readonly layers: readonly Layer[];
  readonly elements: readonly RawElement[];
  readonly smartSymbols: ReadonlyMap<string, readonly Fields[]>;
  readonly symbolsFrom: number;
  readonly labelsFrom: number;
}

export const isRecord = (value: unknown): value is Fields =>
  typeof value === 'object' && value !== null && !Array.isArray(value);
export const str = (value: unknown): string | undefined => (typeof value === 'string' ? value : undefined);
export const num = (value: unknown, otherwise: number): number =>
  typeof value === 'number' && Number.isFinite(value) ? value : otherwise;
export const records = (value: unknown): Fields[] => (Array.isArray(value) ? value.filter(isRecord) : []);
export const textOf = (value: unknown): Text | undefined => (isRecord(value) ? (value as Text) : undefined);
export const points = (value: unknown): Point[] =>
  Array.isArray(value)
    ? value.flatMap((p): Point[] =>
        Array.isArray(p) && typeof p[0] === 'number' && typeof p[1] === 'number' ? [[p[0], p[1]]] : [],
      )
    : [];

/** The text in the user's language, else English, else any. */
export function pick(text: Text | undefined, culture: string): string {
  if (text === undefined) {
    return '';
  }
  const language = culture.split('-')[0] ?? culture;
  return text[language] ?? text['en'] ?? Object.values(text).find((v) => v !== undefined) ?? '';
}

function element(value: Fields): value is RawElement {
  return typeof value.id === 'string' && typeof value.type === 'string' && typeof value.layer === 'string';
}

/**
 * Reads a document of `GET /synoptics/{id}`; `undefined` when it is not one, or of a newer version. What one element
 * holds is judged where it is drawn, so that one broken element never loses the plan.
 */
export function readPlan(value: unknown): Plan | undefined {
  if (!isRecord(value)) {
    return undefined;
  }
  const document = migrate(value as Record<string, unknown>) as Fields | undefined;
  if (document === undefined || !isRecord(document.canvas)) {
    return undefined;
  }
  const canvas = document.canvas;
  const background = isRecord(canvas.background) ? canvas.background : undefined;
  const settings = isRecord(document.settings) && isRecord(document.settings.lod) ? document.settings.lod : {};
  const file = str(background?.file);
  return {
    id: str(document.id) ?? '',
    kind: str(document.kind) ?? 'plan',
    name: textOf(document.name) ?? {},
    location: str(document.location),
    width: num(canvas.width, 1000),
    height: num(canvas.height, 1000),
    background:
      background === undefined || file === undefined
        ? undefined
        : {
            file,
            kind: str(background.kind) ?? 'image',
            opacity: num(background.opacity, 1),
            light: background.ground === 'light',
          },
    backgroundMissing: canvas.backgroundMissing === true,
    layers: records(document.layers).map((l) => ({
      id: str(l.id) ?? '',
      name: textOf(l.name) ?? {},
      visible: l.visible !== false,
      minZoom: num(l.minZoom, 0),
      maxZoom: num(l.maxZoom, Infinity),
    })),
    elements: records(document.elements).filter(element),
    // Those of the site come with the answer; what the plan itself holds goes before them.
    smartSymbols: new Map(
      [...records(document.librarySymbols), ...records(document.smartSymbols)].map((s) => [
        str(s.id) ?? '',
        records(s.elements),
      ]),
    ),
    symbolsFrom: num(settings.symbolsFrom, 0.25),
    labelsFrom: num(settings.labelsFrom, 0.6),
  };
}
