/** The part of Electron's `DownloadItem` that is used here. */
export interface FollowedDownload {
  getURL(): string;
  getFilename(): string;
  getReceivedBytes(): number;
  canResume(): boolean;
  resume(): void;
  cancel(): void;
  on(event: 'updated', listener: (event: unknown, state: 'progressing' | 'interrupted') => void): unknown;
  once(event: 'done', listener: (event: unknown, state: 'completed' | 'cancelled' | 'interrupted') => void): unknown;
}

const firstPauseMs = 1_000;
const longestPauseMs = 30_000;
/** The node lets a download go on for 10 min after its last byte (spec FIL §6.6). */
const patienceMs = 10 * 60_000;

/**
 * Follows a file that comes from the node to the disk (spec DSK §6): after a cut it goes on where it was, and the person is told when it is
 * there or when it failed, as a large one takes long and the shell has no list of downloads.
 */
export function followDownload(
  item: FollowedDownload,
  options: { onEnd(result: 'saved' | 'failed', name: string): void; log?: ((message: string) => void) | undefined },
): void {
  if (!/^https?:/.test(item.getURL())) {
    return; // Made by the page itself: it is there at once.
  }
  let pause = firstPauseMs;
  let received = 0;
  let cutAt: number | undefined;
  let retry: ReturnType<typeof setTimeout> | undefined;
  let gaveUp = false;
  item.on('updated', (_event, state) => {
    if (item.getReceivedBytes() > received) {
      received = item.getReceivedBytes();
      pause = firstPauseMs;
      cutAt = undefined;
    }
    if (state !== 'interrupted' || retry !== undefined) {
      return;
    }
    cutAt ??= Date.now();
    if (!item.canResume() || Date.now() - cutAt >= patienceMs) {
      gaveUp = true;
      item.cancel();
      return;
    }
    options.log?.('download interrupted, it goes on');
    retry = setTimeout(() => {
      retry = undefined;
      item.resume();
    }, pause);
    pause = Math.min(pause * 2, longestPauseMs);
  });
  item.once('done', (_event, state) => {
    clearTimeout(retry);
    if (state === 'completed') {
      options.onEnd('saved', item.getFilename());
    } else if (state === 'interrupted' || gaveUp) {
      options.onEnd('failed', item.getFilename());
    }
  });
}
