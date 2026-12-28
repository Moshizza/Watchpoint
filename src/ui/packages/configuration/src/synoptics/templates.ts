import type { Text } from '@watchpoint/operation/synoptics';
import type { LocationRecord } from '../registry/registryApi.ts';
import type { LocalizedName } from '../shared/configApi.ts';
import { place, type PlanSettings } from './commands.ts';
import { newDocument, type PlanDocument, type PlanElement } from './document.ts';

/** What a new plan starts with (spec SYN §10). */
export const templates = ['blank', 'dashboard', 'building'] as const;
export type Template = (typeof templates)[number];

/** The grid of a dashboard. */
export const dashboardGrid = { columns: 12, rowHeight: 80 };

/** A plan is as large as a common screen. A dashboard is smaller, since the letters of its widgets grow with the zoom; in whole columns and rows. */
export const sizeOf = (template: Template) =>
  template === 'dashboard' ? { width: 1_200, height: 800 } : { width: 1_600, height: 1_000 };

/** The places directly under one, in their order, of those the person may see. */
export const childrenOfPlace = (locations: readonly LocationRecord[], parent: string | undefined) =>
  locations
    .filter((one) => parent !== undefined && one.parentId === parent)
    .sort((a, b) => a.sortOrder - b.sortOrder || a.name.default.localeCompare(b.name.default));

/** A name of the registry on a plan: its default stands where a plan looks when a language has none. */
export function textOfName(name: LocalizedName): Text {
  const translations = (name as Partial<LocalizedName>).translations ?? {};
  const [fr, ar] = [translations['fr'], translations['ar']];
  return {
    en: translations['en'] ?? name.default,
    ...(fr === undefined ? {} : { fr }),
    ...(ar === undefined ? {} : { ar }),
  };
}

/** How many zones stand beside each other, so that each is somewhat wider than high. */
const besides = (count: number, width: number, height: number) =>
  Math.min(count, Math.max(1, Math.round(Math.sqrt((count * width) / height / 1.6))));

type Bare = Readonly<Record<string, unknown>> & { readonly type: string };

function building(settings: PlanSettings, children: readonly LocationRecord[]): Bare[] {
  const { width, height } = settings;
  const gap = Math.min(width, height) * 0.03;
  const title = height * 0.05;
  const top = title * 1.4 + 2 * gap;
  const columns = besides(children.length, width - gap, height - top);
  const rows = Math.ceil(children.length / columns);
  const w = (width - gap) / columns - gap;
  const h = (height - top) / rows - gap;
  // Small enough for the narrow zone of a place with many rooms.
  const letters = Math.min(height * 0.03, h * 0.18, w * 0.1);
  return [
    {
      type: 'text',
      text: settings.name,
      x: place(gap),
      y: place(gap),
      w: place(width - 2 * gap),
      fontSize: place(title),
    },
    ...children.flatMap((child, i): Bare[] => {
      const x = gap + (i % columns) * (w + gap);
      const y = top + Math.floor(i / columns) * (h + gap);
      const name = textOfName(child.name);
      const corners = [
        [0, 0],
        [w, 0],
        [w, h],
        [0, h],
      ].map((corner) => corner.map(place));
      return [
        {
          type: 'zone',
          x: place(x),
          y: place(y),
          points: corners,
          location: child.id,
          onClick: 'navigate',
          label: name,
        },
        {
          type: 'text',
          text: name,
          x: place(x + letters / 2),
          y: place(y + letters / 2),
          w: place(w - letters),
          fontSize: place(letters),
        },
      ];
    }),
  ];
}

function dashboard({ location, width, height }: PlanSettings): Bare[] {
  const column = width / dashboardGrid.columns;
  const rows = Math.max(4, Math.floor(height / dashboardGrid.rowHeight));
  const widget = (kind: string, at: readonly [number, number, number, number], more: object = {}): Bare => ({
    type: 'widget',
    widget: kind,
    x: place(at[0] * column),
    y: at[1] * dashboardGrid.rowHeight,
    w: place(at[2] * column),
    h: at[3] * dashboardGrid.rowHeight,
    ...more,
  });
  const filter = location === undefined ? {} : { filter: { locations: [location] } };
  return [
    ...(location === undefined ? [] : [widget('stateCounters', [0, 0, 9, 2], { location })]),
    widget('clock', [9, 0, 3, 2]),
    widget('alarmList', [0, 2, 7, rows - 2], filter),
    widget('eventList', [7, 2, 5, rows - 2], filter),
  ];
}

/** A new plan of a template. */
export function planOf(
  template: Template,
  settings: PlanSettings,
  from: { readonly id: string; readonly layerName: Text; readonly children: readonly LocationRecord[] },
): PlanDocument {
  const empty = newDocument({ ...settings, id: from.id, layerName: from.layerName });
  const layer = empty.layers[0]?.id ?? '';
  const parts =
    template === 'blank' ? [] : template === 'dashboard' ? dashboard(settings) : building(settings, from.children);
  return {
    ...empty,
    ...(template === 'dashboard' ? { kind: 'dashboard', grid: dashboardGrid } : {}),
    elements: parts.map((part) => ({ ...part, id: crypto.randomUUID(), layer }) as unknown as PlanElement),
  };
}
