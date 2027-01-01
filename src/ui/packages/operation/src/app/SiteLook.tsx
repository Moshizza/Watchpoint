import { applySkin, knownSkin, type SkinName } from '@watchpoint/ui';
import { useEffect } from 'react';
import type { OperationPlatform } from '../platform.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { useOperation } from './context.tsx';

const key = 'wp.skin';
/**
 * Nothing tells a client of a new look: it asks this often, and when its window comes to the front. Not when the connection returns: then
 * every client comes at the same moment (spec UIO §6.1).
 */
export const lookAgainMs = 60_000;

/** The look of the site at the last start, for the time until the node answers: the page does not change its colours then. */
export const rememberedSkin = (storage: Pick<OperationPlatform['storage'], 'get'>): SkinName =>
  knownSkin(storage.get(key));

/** Shows the whole program, the sign-in page too, in the look of the site (`system/info`, spec UIC §9.1). */
export function SiteLook() {
  const { platform } = useOperation();
  const { data } = useSiteInfo({ refetchInterval: lookAgainMs });
  const skin = data === undefined ? undefined : knownSkin(data.appearance?.skin);
  useEffect(() => {
    if (skin !== undefined) {
      applySkin(skin);
      platform.storage.set(key, skin);
    }
  }, [skin, platform]);
  return null;
}
