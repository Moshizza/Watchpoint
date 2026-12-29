import { describe, expect, it } from 'vitest';
import { largestPage, readWhole } from './pages.ts';

describe('readWhole', () => {
  it('UIC-U-087 reads a list to its end, in the largest pages, with what was asked for', async () => {
    const asked: string[] = [];
    const all = Array.from({ length: 2500 }, (_, i) => i);
    const items = await readWhole<number>(
      {
        request: (_, path) => {
          asked.push(path);
          const params = new URL(path, 'http://x').searchParams;
          const from = Number(params.get('cursor') ?? 0);
          const to = from + Number(params.get('limit'));
          return Promise.resolve({ items: all.slice(from, to), nextCursor: to < all.length ? String(to) : null });
        },
      },
      '/api/v1/things',
      { view: 'configuration', text: undefined },
    );
    expect(items).toEqual(all);
    expect(asked).toEqual(
      ['', '&cursor=1000', '&cursor=2000'].map(
        (more) => `/api/v1/things?view=configuration&limit=${String(largestPage)}${more}`,
      ),
    );
  });

  it('UIC-U-087 a list without a cursor is one page, and one that never ends is an error', async () => {
    const once = { request: () => Promise.resolve({ items: ['a'] }) };
    expect(await readWhole(once, '/a')).toEqual(['a']);
    const again = { request: () => Promise.resolve({ items: ['a'], nextCursor: 'same' }) };
    await expect(readWhole(again, '/a')).rejects.toThrow('same page');
    const broken = { request: () => Promise.reject(new Error('lost')) };
    await expect(readWhole(broken, '/a')).rejects.toThrow('lost');
  });
});
