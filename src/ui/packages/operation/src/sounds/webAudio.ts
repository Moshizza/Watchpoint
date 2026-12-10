import type { SoundHandle } from '../platform.ts';

/** The part of `AudioContext` the tones need (injected in tests). */
export interface AudioContextLike {
  readonly currentTime: number;
  readonly destination: unknown;
  createOscillator(): {
    type: string;
    frequency: { value: number };
    connect(target: unknown): unknown;
    start(when: number): void;
    stop(when: number): void;
  };
  createGain(): {
    gain: { value: number; setValueAtTime(value: number, when: number): unknown };
    connect(target: unknown): unknown;
  };
  resume?(): Promise<void>;
}

interface Pattern {
  /** Beep frequencies in Hz, one beep each. */
  beeps: number[];
  /** Beep length and gap, seconds. */
  beep: number;
  gap: number;
  /** Silence after the pattern before it repeats (loops only), seconds. */
  pause: number;
}

/**
 * Built-in alarm tones per priority band (UIO §9, until site sound files exist): critical is a two-tone
 * alternation meant to loop, high three beeps, medium two, low one; anything else (info) is silent.
 */
export const bandPatterns: Readonly<Record<string, Pattern>> = {
  critical: { beeps: [988, 740, 988, 740], beep: 0.18, gap: 0.06, pause: 0.5 },
  high: { beeps: [880, 880, 880], beep: 0.15, gap: 0.1, pause: 1 },
  medium: { beeps: [660, 660], beep: 0.18, gap: 0.12, pause: 1.5 },
  low: { beeps: [523], beep: 0.25, gap: 0, pause: 2 },
};

const silent: SoundHandle = { stop: () => undefined };

/**
 * `OperationPlatform.playSound` on Web Audio (UIO §3.1 default): synthesised tones, no files. Without an
 * audio context (tests, very old engines) it plays nothing. The context is created on first use; browsers
 * keep it suspended until a user interaction (the autoplay banner, UIO §9).
 */
export function createWebAudioSounds(
  createContext: () => AudioContextLike | undefined = defaultContext,
  timers: Pick<typeof globalThis, 'setInterval' | 'clearInterval'> = globalThis,
): (soundId: string, loop: boolean) => SoundHandle {
  let context: AudioContextLike | undefined;
  return (soundId, loop) => {
    const pattern = bandPatterns[soundId];
    if (pattern === undefined) {
      return silent;
    }
    context ??= createContext();
    const audio = context;
    if (audio === undefined) {
      return silent;
    }
    void audio.resume?.().catch(() => undefined);
    const stops: (() => void)[] = [];
    const play = () => {
      let at = audio.currentTime + 0.02;
      for (const frequency of pattern.beeps) {
        const oscillator = audio.createOscillator();
        const gain = audio.createGain();
        oscillator.type = 'square';
        oscillator.frequency.value = frequency;
        gain.gain.setValueAtTime(0.15, at);
        gain.gain.setValueAtTime(0, at + pattern.beep);
        oscillator.connect(gain);
        gain.connect(audio.destination);
        oscillator.start(at);
        oscillator.stop(at + pattern.beep);
        stops.push(() => {
          try {
            oscillator.stop(0);
          } catch {
            // Already stopped.
          }
        });
        at += pattern.beep + pattern.gap;
      }
    };
    play();
    const length = pattern.beeps.length * (pattern.beep + pattern.gap) + pattern.pause;
    const timer = loop ? timers.setInterval(play, Math.round(length * 1000)) : undefined;
    return {
      stop: () => {
        if (timer !== undefined) {
          timers.clearInterval(timer);
        }
        for (const stop of stops.splice(0)) {
          stop();
        }
      },
    };
  };
}

function defaultContext(): AudioContextLike | undefined {
  const Context = (globalThis as { AudioContext?: new () => AudioContextLike }).AudioContext;
  return Context === undefined ? undefined : new Context();
}
