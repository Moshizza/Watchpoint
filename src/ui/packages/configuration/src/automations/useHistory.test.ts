import { act, renderHook } from '@testing-library/react';
import { useState } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useHistory } from './useHistory.ts';

type Doc = Record<string, unknown>;
const start: Doc = { name: 'a', nodes: [{ id: 'x' }, { id: 'y' }] };

const render = () =>
  renderHook(() => {
    const [value, setValue] = useState<Doc>(start);
    return { value, setValue, history: useHistory(value, setValue) };
  });

describe('undo and redo', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('AUT-U-203 what is typed in one go is one step; another field, a pause or a new step begins the next one', () => {
    const { result } = render();
    const change = (next: Doc) => {
      act(() => {
        result.current.history.change({ ...result.current.value, ...next });
      });
    };
    const go = (way: 'undo' | 'redo') => {
      act(() => result.current.history[way]?.());
      return result.current.value;
    };
    expect(result.current.history.undo).toBeUndefined();
    change({ name: 'ab' });
    change({ name: 'abc' });
    change({ nodes: [{ id: 'x' }, { id: 'y', text: 't' }] });
    vi.advanceTimersByTime(1500);
    change({ nodes: [{ id: 'x' }, { id: 'y', text: 'to' }] });
    change({ nodes: [{ id: 'x' }] });
    expect(go('undo')['nodes']).toHaveLength(2);
    expect(go('undo')['nodes']).toMatchObject([{ id: 'x' }, { id: 'y', text: 't' }]);
    expect(go('undo')).toMatchObject({ name: 'abc', nodes: start['nodes'] });
    // The very document it began with: nothing is unsaved any more.
    expect(go('undo')).toBe(start);
    expect(result.current.history.undo).toBeUndefined();
    expect(go('redo')).toMatchObject({ name: 'abc' });
    change({ name: 'other' });
    expect(result.current.history.redo).toBeUndefined();
  });

  it('AUT-U-203 a document that comes from elsewhere has no past here', () => {
    const { result } = render();
    act(() => {
      result.current.history.change({ ...start, name: 'mine' });
    });
    // Saved, and read back: the same, with its members in another order.
    act(() => {
      result.current.setValue({ nodes: structuredClone(start['nodes']), name: 'mine' });
    });
    expect(result.current.history.undo).toBeDefined();
    act(() => {
      result.current.setValue({ ...start, name: 'theirs' });
    });
    expect(result.current.history.undo).toBeUndefined();
    act(() => {
      result.current.history.change({ ...result.current.value, name: 'again' });
    });
    act(() => result.current.history.undo?.());
    expect(result.current.value['name']).toBe('theirs');
  });
});
