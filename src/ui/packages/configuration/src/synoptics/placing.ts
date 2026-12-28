import { isRecord, num, str } from '@watchpoint/operation/synoptics';
import { hasSemicolons, parseCsv } from '../registry/ImportExportDialog.tsx';
import type { DeviceRecord } from '../registry/registryApi.ts';
import { freeLayer } from './clipboard.ts';
import { place } from './commands.ts';
import { changeable, rootIds, type PlanDocument, type PlanElement } from './document.ts';
import type { Command } from './history.ts';
import { numberFrom } from './numbers.ts';
import type { At } from './picking.ts';

/** The devices that have a symbol on the plan, with the element that shows them; the uppermost when there are several. */
export function placedDevices(document: PlanDocument): ReadonlyMap<string, string> {
  const placed = new Map<string, string>();
  for (const e of document.elements) {
    const { parameters } = e as unknown as { readonly parameters?: unknown };
    if (e.type === 'smartSymbolInstance' && isRecord(parameters)) {
      // A text is written by language: what is a word is a device.
      for (const value of Object.values(parameters)) {
        if (typeof value === 'string' && !placed.has(value)) {
          placed.set(value, e.id);
        }
      }
    }
  }
  for (const e of document.elements) {
    const device = e.type === 'device' ? str(e.device) : undefined;
    if (device !== undefined) {
      placed.set(device, e.id);
    }
  }
  return placed;
}

/** The size a symbol has when none is written (the viewer's). */
const usualSize = 32;

/** How large a new symbol is: as the last one on the plan, else as it is seen at the zoom of now. */
export function symbolSize(document: PlanDocument, unit: number): number {
  const last = document.elements.findLast((e) => e.type === 'device');
  return last === undefined ? Math.max(1, Math.round(usualSize * unit)) : num(last.size, usualSize);
}

/**
 * The places of several symbols, from the first one on: one after the other, or in as many rows as there are in a row.
 * What does not fit beside each other goes on below; what does not fit at all is kept on the plan.
 */
export function arranged(
  count: number,
  from: At,
  as: 'row' | 'grid',
  size: number,
  canvas: { readonly width: number; readonly height: number },
): At[] {
  const apart = size * 2;
  const room = (length: number, start: number) => Math.max(1, Math.floor((length - start) / apart) + 1);
  const wanted = as === 'row' ? count : Math.ceil(Math.sqrt(count));
  // Moved to the left as far as needed, before it is broken into rows.
  const left = Math.max(0, Math.min(from.x, canvas.width - (wanted - 1) * apart));
  const columns = Math.min(wanted, room(canvas.width, left));
  const rows = Math.ceil(count / columns);
  const top = Math.max(0, Math.min(from.y, canvas.height - (rows - 1) * apart));
  // Closer than usual only when the plan is too low for all of them.
  const down = rows < 2 ? 0 : Math.min(apart, (canvas.height - top) / (rows - 1));
  return Array.from({ length: count }, (_, i) => ({
    x: place(left + (i % columns) * apart),
    y: place(top + Math.floor(i / columns) * down),
  }));
}

/** Where the first of several symbols stands, so that all of them are around a place. */
export function around(count: number, middle: At, as: 'row' | 'grid', size: number): At {
  const columns = as === 'row' ? count : Math.ceil(Math.sqrt(count));
  const rows = Math.ceil(count / columns);
  return { x: middle.x - (columns - 1) * size, y: middle.y - (rows - 1) * size };
}

/** Puts devices onto the plan as one change: bound, with the symbol of their type, on the uppermost free layer. */
export function putDevices(
  devices: readonly string[],
  at: readonly At[],
  size: number,
  newId: (index: number) => string,
): { readonly command: Command; readonly ids: readonly string[] } {
  const ids = devices.map((_, i) => newId(i));
  return {
    ids,
    command: (document) => {
      const layer = freeLayer(document);
      if (layer === undefined || devices.length === 0) {
        return document;
      }
      const added = devices.map(
        (device, i) =>
          ({
            id: ids[i],
            type: 'device',
            layer,
            device,
            x: place(at[i]?.x ?? 0),
            y: place(at[i]?.y ?? 0),
            ...(size === usualSize ? {} : { size }),
          }) as PlanElement,
      );
      return { ...document, elements: [...document.elements, ...added] };
    },
  };
}

export interface Position extends At {
  readonly device: string;
}

export interface LineProblem {
  readonly line: number;
  readonly reason: 'unknown' | 'ambiguous' | 'cells' | 'numbers' | 'outside' | 'twice';
  readonly id: string;
}

/** The most lines that are read, and the most devices they are looked for among: with more nothing is read. */
export const mostLines = 20_000;

/**
 * Reads positions from a CSV file: `deviceId or nativeId, x, y`, in units of the plan. Every line that cannot be used is
 * named; nothing is guessed, also not which of two devices with the same native id is meant. A file with a semicolon in its
 * first line is parted by semicolons alone, and its decimals may have a comma.
 */
export function readPositions(
  text: string,
  devices: readonly DeviceRecord[],
  canvas: { readonly width: number; readonly height: number },
): { readonly found: readonly Position[]; readonly problems: readonly LineProblem[] } {
  const byId = new Map(devices.map((d) => [d.id, d.id]));
  const byNative = new Map<string, string | null>();
  devices.forEach((d) => {
    byNative.set(d.nativeId, byNative.has(d.nativeId) ? null : d.id);
  });
  const found = new Map<string, Position>();
  const problems: LineProblem[] = [];
  parseCsv(text, hasSemicolons(text) ? ';' : ',').forEach((cells, index) => {
    const id = cells[0]?.trim() ?? '';
    const [x, y] = [numberFrom(cells[1] ?? ''), numberFrom(cells[2] ?? '')];
    if (cells.every((cell) => cell.trim() === '')) {
      return;
    }
    const device = byId.get(id) ?? byNative.get(id);
    if (index === 0 && device === undefined && x === undefined && y === undefined) {
      // The names of the columns.
      return;
    }
    const reason =
      device === undefined
        ? 'unknown'
        : device === null
          ? 'ambiguous'
          : cells.slice(3).some((cell) => cell.trim() !== '')
            ? 'cells'
            : x === undefined || y === undefined
              ? 'numbers'
              : x < 0 || y < 0 || x > canvas.width || y > canvas.height
                ? 'outside'
                : found.has(device)
                  ? 'twice'
                  : undefined;
    if (reason !== undefined) {
      problems.push({ line: index + 1, reason, id });
    } else if (typeof device === 'string' && x !== undefined && y !== undefined) {
      found.set(device, { device, x, y });
    }
  });
  return { found: [...found.values()], problems };
}

/**
 * Puts devices to positions: those on the plan are moved, the others are added, as one change. `left`: those that are
 * locked, in a group or in a smart symbol, whose place is not theirs alone.
 */
export function placeAt(
  document: PlanDocument,
  positions: readonly Position[],
  size: number,
  newId: (index: number) => string,
): { readonly command: Command; readonly ids: readonly string[]; readonly left: readonly string[] } {
  const placed = placedDevices(document);
  const symbols = new Set(document.elements.filter((e) => e.type === 'device').map((e) => e.id));
  const free = new Set([...changeable(document, rootIds(document))].filter((id) => symbols.has(id)));
  const known = positions.filter((p) => placed.has(p.device));
  const moved = new Map(
    known.flatMap((p) => {
      const id = placed.get(p.device) ?? '';
      return free.has(id) ? [[id, p] as const] : [];
    }),
  );
  const fresh = positions.filter((p) => !placed.has(p.device));
  const added = putDevices(
    fresh.map((p) => p.device),
    fresh,
    size,
    newId,
  );
  return {
    left: known.filter((p) => !free.has(placed.get(p.device) ?? '')).map((p) => p.device),
    ids: [...moved.keys(), ...added.ids],
    command: (now) => {
      const elements = now.elements.map((e) => {
        const to = moved.get(e.id);
        return to === undefined ? e : { ...e, x: place(to.x), y: place(to.y) };
      });
      return added.command(moved.size === 0 ? now : { ...now, elements });
    },
  };
}
