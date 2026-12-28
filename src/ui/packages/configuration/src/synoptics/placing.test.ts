import { describe, expect, it } from 'vitest';
import { parseCsv } from '../registry/ImportExportDialog.tsx';
import { device } from '../test-support/registry.tsx';
import { planContent } from '../test-support/plans.tsx';
import { openDocument, type PlanDocument } from './document.ts';
import { arranged, placeAt, placedDevices, putDevices, readPositions, symbolSize } from './placing.ts';

const documentOf = (elements: object[], more: object = {}) =>
  openDocument({ ...planContent('p1', elements), ...more }) as PlanDocument;
const devices = (n: number) => Array.from({ length: n }, (_, i) => `d${String(i)}`);

describe('putting devices onto a plan', () => {
  it('SYN-U-072 knows which devices are on the plan, also those in a group', () => {
    const document = documentOf([
      { type: 'device', device: 'd1' },
      { type: 'group', children: ['e0'] },
      { type: 'value', device: 'd2', property: 'a.b' },
    ]);
    // A value of a device is not the device.
    expect([...placedDevices(document)]).toEqual([['d1', 'e0']]);
  });

  it('SYN-U-074 several devices stand in a row, a symbol apart, and stay on the plan', () => {
    const at = arranged(3, { x: 100, y: 50 }, 'row', 32, { width: 1000, height: 800 });
    expect(at).toEqual([
      { x: 100, y: 50 },
      { x: 164, y: 50 },
      { x: 228, y: 50 },
    ]);
    // Too long for one row: it goes on below.
    const many = arranged(40, { x: 900, y: 50 }, 'row', 32, { width: 1000, height: 800 });
    expect(new Set(many.map((p) => `${String(p.x)} ${String(p.y)}`)).size).toBe(40);
    expect(many.every((p) => p.x >= 0 && p.x <= 1000 && p.y >= 0 && p.y <= 800)).toBe(true);
  });

  it('SYN-U-075 or in a grid, as wide as it is high', () => {
    const at = arranged(9, { x: 100, y: 100 }, 'grid', 32, { width: 1000, height: 800 });
    expect([new Set(at.map((p) => p.x)).size, new Set(at.map((p) => p.y)).size]).toEqual([3, 3]);
    expect(at[0]).toEqual({ x: 100, y: 100 });
  });

  it('SYN-U-310 a new device is bound, has the symbol of its type, and is as large as the others on the plan', () => {
    const document = documentOf([{ type: 'device', device: 'old', size: 80 }]);
    const { command, ids } = putDevices(
      ['d1', 'd2'],
      [
        { x: 5, y: 6 },
        { x: 7, y: 8 },
      ],
      80,
      (i) => `n${String(i)}`,
    );
    const after = command(document);
    expect(ids).toEqual(['n0', 'n1']);
    expect(after.elements.slice(1)).toEqual([
      { id: 'n0', type: 'device', layer: 'l', device: 'd1', x: 5, y: 6, size: 80 },
      { id: 'n1', type: 'device', layer: 'l', device: 'd2', x: 7, y: 8, size: 80 },
    ]);
    expect(symbolSize(document, 10)).toBe(80);
    // The first one of a plan is seen at the zoom of now; the usual size is not written.
    expect(symbolSize(documentOf([]), 10)).toBe(320);
    expect(putDevices(['d1'], [{ x: 0, y: 0 }], 32, () => 'n').command(document).elements[1]).not.toHaveProperty(
      'size',
    );
    // Two thousand at once are one change.
    expect(
      putDevices(devices(2_000), arranged(2_000, { x: 0, y: 0 }, 'grid', 32, document.canvas), 32, String).ids,
    ).toHaveLength(2_000);
  });
});

describe('positions from a CSV file', () => {
  const known = [
    device('d1', 'Door', { nativeId: 'A-1' }),
    device('d2', 'Reader', { nativeId: 'A-2' }),
    device('d3', 'Camera', { nativeId: 'same', serverId: 's1' }),
    device('d4', 'Camera', { nativeId: 'same', serverId: 's2' }),
  ];
  const read = (text: string) => readPositions(text, known, { width: 1000, height: 800 });

  it('SYN-U-076 finds the device by its id or by the one its server gives it, with or without a first line of names', () => {
    const found = [
      { device: 'd1', x: 10, y: 20.5 },
      { device: 'd2', x: 30, y: 40 },
    ];
    expect(read('id,x,y\r\nd1,10,20.5\r\nA-2,30,40\r\n')).toEqual({ found, problems: [] });
    expect(read('A-1;10;20.5\n\n"d2"; 30 ;40')).toEqual({ found, problems: [] });
  });

  it('SYN-U-323 reads a file whose cells are parted by semicolons, with decimal commas, as a French spreadsheet writes it', () => {
    expect(read('Équipement;x;y\r\nd1;12,5;30\r\nA-2;1,25;40,5\r\n')).toEqual({
      found: [
        { device: 'd1', x: 12.5, y: 30 },
        { device: 'd2', x: 1.25, y: 40.5 },
      ],
      problems: [],
    });
    // Parted by commas, a decimal comma gives a cell too many: that is said, and the device goes nowhere.
    expect(read('d1,12,5,30\nd2,1,2,\n')).toEqual({
      found: [{ device: 'd2', x: 1, y: 2 }],
      problems: [{ line: 1, reason: 'cells', id: 'd1' }],
    });
  });

  it('SYN-U-326 the reader of CSV files parts the cells by one sign, the one the service takes', () => {
    // The names of the columns say it; what the other sign parts stays in one cell, as the import of devices has it.
    expect(parseCsv('id;name;x\nd1;Hall, north;12,5')).toEqual([
      ['id', 'name', 'x'],
      ['d1', 'Hall, north', '12,5'],
    ]);
    expect(parseCsv('id,tags\nd1,a;b')).toEqual([
      ['id', 'tags'],
      ['d1', 'a;b'],
    ]);
    expect(parseCsv('"a;b;c",d\n1,2')).toEqual([
      ['a;b;c', 'd'],
      ['1', '2'],
    ]);
  });

  it('SYN-U-311 says of every line that cannot be used what is wrong with it, and takes the others', () => {
    const { found, problems } = read(
      ['nobody,1,1', 'same,1,1', 'd1,here,1', 'd1,5', 'd2,1000,800', 'd2,1,1', 'd1,1001,0', 'd1,1,-1', 'd1,,3'].join(
        '\n',
      ),
    );
    expect(found).toEqual([{ device: 'd2', x: 1000, y: 800 }]);
    expect(problems).toEqual([
      { line: 1, reason: 'unknown', id: 'nobody' },
      { line: 2, reason: 'ambiguous', id: 'same' },
      { line: 3, reason: 'numbers', id: 'd1' },
      { line: 4, reason: 'numbers', id: 'd1' },
      { line: 6, reason: 'twice', id: 'd2' },
      { line: 7, reason: 'outside', id: 'd1' },
      { line: 8, reason: 'outside', id: 'd1' },
      { line: 9, reason: 'numbers', id: 'd1' },
    ]);
  });

  it('SYN-U-312 moves what is on the plan already instead of putting it there twice, and leaves what cannot be moved', () => {
    const document = documentOf(
      [
        { type: 'device', device: 'd1', x: 1, y: 1, later: 'kept' },
        { type: 'device', device: 'd2', x: 2, y: 2, locked: true },
        { type: 'device', device: 'd3', x: 3, y: 3 },
        { type: 'group', children: ['e2'], x: 50, y: 0 },
      ],
      {},
    );
    const positions = ['d1', 'd2', 'd3', 'd4'].map((id, i) => ({ device: id, x: 100 + i, y: 200 }));
    const { command, left, ids } = placeAt(document, positions, 32, (i) => `n${String(i)}`);
    const after = command(document);
    expect(after.elements).toHaveLength(5);
    expect(after.elements[0]).toEqual({
      id: 'e0',
      layer: 'l',
      type: 'device',
      device: 'd1',
      x: 100,
      y: 200,
      later: 'kept',
    });
    expect(after.elements[1]).toBe(document.elements[1]);
    // In a group its place is counted from the group: that is for the person to do.
    expect(after.elements[2]).toBe(document.elements[2]);
    expect(after.elements[4]).toMatchObject({ device: 'd4', x: 103, y: 200 });
    expect(left).toEqual(['d2', 'd3']);
    expect(ids).toEqual(['e0', 'n0']);
  });
});
