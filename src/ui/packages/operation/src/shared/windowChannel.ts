import type { WindowChannel } from '../platform.ts';

/** A channel to the other windows of this client: that of the platform, else a `BroadcastChannel` where the runtime has one. */
export function openWindowChannel(
  platform: { windowChannel?(name: string): WindowChannel },
  name: string,
): WindowChannel | undefined {
  if (platform.windowChannel !== undefined) {
    return platform.windowChannel(name);
  }
  return typeof BroadcastChannel === 'function' ? new BroadcastChannel(name) : undefined;
}
