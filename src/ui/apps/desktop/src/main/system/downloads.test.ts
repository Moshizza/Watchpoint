import { EventEmitter } from 'node:events';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { followDownload, type FollowedDownload } from './Downloads.ts';

const start = (url = 'https://node.example/api/v1/files/1/content?ticket=t') => {
  const emitter = new EventEmitter();
  const state = { received: 0, resumable: true };
  const resume = vi.fn();
  const cancel = vi.fn(() => {
    emitter.emit('done', {}, 'cancelled');
  });
  const ends: string[] = [];
  followDownload(
    Object.assign(emitter, {
      getURL: () => url,
      getFilename: () => 'Quay.zip',
      getReceivedBytes: () => state.received,
      canResume: () => state.resumable,
      resume,
      cancel,
    }) as unknown as FollowedDownload,
    { onEnd: (result, name) => ends.push(`${result} ${name}`) },
  );
  return { emitter, state, resume, cancel, ends };
};

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('DSK-U-043 downloads', () => {
  it('DSK-U-043 a download that was cut goes on, later each time until bytes come, and its end is told', () => {
    const { emitter, state, resume, ends } = start();
    emitter.emit('updated', {}, 'interrupted');
    emitter.emit('updated', {}, 'interrupted');
    vi.advanceTimersByTime(1_000);
    expect(resume).toHaveBeenCalledTimes(1);
    emitter.emit('updated', {}, 'interrupted');
    vi.advanceTimersByTime(1_999);
    expect(resume).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1);
    expect(resume).toHaveBeenCalledTimes(2);
    state.received = 10;
    emitter.emit('updated', {}, 'progressing');
    emitter.emit('updated', {}, 'interrupted');
    vi.advanceTimersByTime(1_000);
    expect(resume).toHaveBeenCalledTimes(3);
    emitter.emit('done', {}, 'completed');
    expect(ends).toEqual(['saved Quay.zip']);
  });

  it('DSK-U-043 it fails when it cannot go on, or after 10 min without a byte; one that the person ended is not told', () => {
    const refused = start();
    refused.state.resumable = false;
    refused.emitter.emit('updated', {}, 'interrupted');
    expect(refused.ends).toEqual(['failed Quay.zip']);

    const gone = start();
    gone.resume.mockImplementation(() => {
      gone.emitter.emit('updated', {}, 'interrupted');
    });
    gone.emitter.emit('updated', {}, 'interrupted');
    vi.advanceTimersByTime(9 * 60_000);
    expect(gone.ends).toEqual([]);
    vi.advanceTimersByTime(2 * 60_000);
    expect(gone.ends).toEqual(['failed Quay.zip']);

    const ended = start();
    ended.emitter.emit('updated', {}, 'interrupted');
    ended.emitter.emit('done', {}, 'cancelled');
    vi.advanceTimersByTime(60_000);
    expect(ended.resume).not.toHaveBeenCalled();
    expect(ended.ends).toEqual([]);

    const own = start('blob:https://node.example/1');
    own.emitter.emit('done', {}, 'completed');
    expect(own.ends).toEqual([]);
  });
});
