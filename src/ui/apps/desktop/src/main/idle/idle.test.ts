import { describe, expect, it, vi } from 'vitest';
import { memoryJsonFiles } from '../system/files.ts';
import { IdleKeeper } from './IdleKeeper.ts';

const file = '/data/idle.json';

describe('the idle lock in the shell', () => {
  it('DSK-U-040 every window is told, a lock older than the last input does not count, and an input opens nothing', () => {
    const changed = vi.fn();
    const keeper = new IdleKeeper({ files: memoryJsonFiles(), file, changed });
    expect(keeper.load('p', 'u')).toBeUndefined();
    keeper.input('p', 'u', 500);
    expect(changed).not.toHaveBeenCalled();

    keeper.open('p', 'u', 1_000);
    keeper.input('p', 'u', 5_000);
    expect(changed).toHaveBeenLastCalledWith('u', { last: 5_000, locked: false });
    expect(keeper.lock('p', 'u', 1_000)).toEqual({ last: 5_000, locked: false });
    expect(keeper.lock('p', 'u', 5_000)).toEqual({ last: 5_000, locked: true });
    expect(changed).toHaveBeenLastCalledWith('u', { last: 5_000, locked: true });
    keeper.input('p', 'u', 9_000);
    expect(keeper.load('p', 'u')).toEqual({ last: 5_000, locked: true });
    expect(keeper.load('other', 'u')).toBeUndefined();
  });

  it('DSK-U-041 a client that was locked starts locked, the last input is at most 10 s old, and a removed profile leaves nothing', () => {
    const files = memoryJsonFiles();
    const start = () => new IdleKeeper({ files, file, changed: () => undefined });
    const first = start();
    first.open('p', 'u', 100_000);
    first.input('p', 'u', 105_000);
    expect(start().load('p', 'u')).toEqual({ last: 100_000, locked: false });
    first.input('p', 'u', 110_000);
    expect(start().load('p', 'u')).toEqual({ last: 110_000, locked: false });
    first.lock('p', 'u', 110_000);
    expect(start().load('p', 'u')).toEqual({ last: 110_000, locked: true });

    first.removeProfile('p');
    expect(start().load('p', 'u')).toBeUndefined();
    files.data.set(file, '{"version":1,"entries":{"p\\nu":{"last":"x"}}}');
    expect(start().load('p', 'u')).toBeUndefined();
  });
});
