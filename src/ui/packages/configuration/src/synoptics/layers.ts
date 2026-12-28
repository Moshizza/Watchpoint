import type { Text } from '@watchpoint/operation/synoptics';
import { changeable, withChildren, type PlanDocument } from './document.ts';
import type { Command } from './history.ts';

type Layer = PlanDocument['layers'][number];

/** What a person says about a layer; a zoom that is not given is no limit. */
export interface LayerSettings {
  readonly name: Text;
  readonly minZoom: number | undefined;
  readonly maxZoom: number | undefined;
  readonly visible: boolean;
  readonly locked: boolean;
}

/** The layer with what was said; what is usual is not written, as if it had never been changed. */
function changed(layer: Layer, to: Partial<LayerSettings>): Layer {
  const next = new Map<string, unknown>([...Object.entries(layer), ...Object.entries(to)]);
  const usual: Readonly<Record<keyof Omit<LayerSettings, 'name'>, unknown>> = {
    minZoom: undefined,
    maxZoom: undefined,
    visible: true,
    locked: false,
  };
  for (const [key, value] of Object.entries(usual)) {
    if (key in to && next.get(key) === value) {
      next.delete(key);
    }
  }
  return Object.fromEntries(next) as unknown as Layer;
}

/** Puts a new layer over the others. */
export const addLayer =
  (id: string, settings: Pick<LayerSettings, 'name' | 'minZoom' | 'maxZoom'>): Command =>
  (document) => ({ ...document, layers: [...document.layers, changed({ id }, settings)] });

export const setLayer =
  (id: string, to: Partial<LayerSettings>): Command =>
  (document) =>
    document.layers.some((l) => l.id === id)
      ? { ...document, layers: document.layers.map((l) => (l.id === id ? changed(l, to) : l)) }
      : document;

/** One step over (1) or under (-1) its neighbour: later layers are drawn over earlier ones. */
export const moveLayer =
  (id: string, by: 1 | -1): Command =>
  (document) => {
    const from = document.layers.findIndex((l) => l.id === id);
    const [layer, other] = [document.layers[from], document.layers[from + by]];
    if (layer === undefined || other === undefined) {
      return document;
    }
    const swapped = document.layers.map((l) => (l === layer ? other : l === other ? layer : l));
    return { ...document, layers: swapped };
  };

/** Whether a layer can go: what is on it would go with it, so it has to be empty, and one always stays. */
export const isRemovable = (document: PlanDocument, id: string) =>
  document.layers.length > 1 && !document.elements.some((e) => e.layer === id);

export const removeLayer =
  (id: string): Command =>
  (document) =>
    isRemovable(document, id) && document.layers.some((l) => l.id === id)
      ? { ...document, layers: document.layers.filter((l) => l.id !== id) }
      : document;

/** Puts elements on another layer, a group with what is in it. */
export const toLayer =
  (ids: readonly string[], layer: string): Command =>
  (document) => {
    if (!document.layers.some((l) => l.id === layer && l.locked !== true)) {
      return document;
    }
    const going = withChildren(document, changeable(document, ids));
    return document.elements.some((e) => going.has(e.id) && e.layer !== layer)
      ? { ...document, elements: document.elements.map((e) => (going.has(e.id) ? { ...e, layer } : e)) }
      : document;
  };
