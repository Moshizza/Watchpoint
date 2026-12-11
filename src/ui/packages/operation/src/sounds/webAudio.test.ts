import { describe, expect, it, vi } from 'vitest';
import { createWebAudioSounds, type AudioContextLike } from './webAudio.ts';

function fakeContext() {
  const started: { frequency: number; at: number }[] = [];
  const stopped: number[] = [];
  const context: AudioContextLike = {
    currentTime: 10,
    destination: {},
    createOscillator: () => {
      const oscillator = {
        type: 'sine',
        frequency: { value: 0 },
        connect: () => undefined,
        start: (at: number) => started.push({ frequency: oscillator.frequency.value, at }),
        stop: (at: number) => stopped.push(at),
      };
      return oscillator;
    },
    createGain: () => ({ gain: { value: 1, setValueAtTime: () => undefined }, connect: () => undefined }),
    resume: () => Promise.resolve(),
  };
  return { context, started, stopped };
}

describe('built-in alarm tones', () => {
  it('UIO-U-055 one tone pattern per band, none for info; the critical loop repeats until stopped', () => {
    vi.useFakeTimers();
    try {
      const { context, started } = fakeContext();
      const create = vi.fn(() => context);
      const play = createWebAudioSounds(create);
      expect(play('info', false)).toBeDefined();
      expect(create).not.toHaveBeenCalled();
      play('low', false);
      play('medium', false);
      play('high', false);
      expect(started.map((s) => s.frequency)).toEqual([523, 660, 660, 880, 880, 880]);
      expect(create).toHaveBeenCalledTimes(1);

      started.length = 0;
      const loop = play('critical', true);
      expect(started).toHaveLength(4);
      vi.advanceTimersByTime(1_500);
      expect(started).toHaveLength(8);
      loop.stop();
      vi.advanceTimersByTime(5_000);
      expect(started).toHaveLength(8);
    } finally {
      vi.useRealTimers();
    }
  });

  it('UIO-U-055 no audio context: silent, never throwing', () => {
    const play = createWebAudioSounds(() => undefined);
    expect(() => play('critical', true).stop()).not.toThrow();
  });
});
