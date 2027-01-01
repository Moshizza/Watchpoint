import { applySkin, knownSkin, type OwnColours, type SkinName } from '@watchpoint/ui';
import { useEffect } from 'react';
import type { OperationPlatform } from '../platform.ts';
import { useSiteInfo } from '../shared/queries.ts';
import { useOperation } from './context.tsx';

const key = 'wp.skin';
const coloursKey = 'wp.colours';
/**
 * Nothing tells a client of a new look: it asks this often, and when its window comes to the front. Not when the connection returns: then
 * every client comes at the same moment (spec UIO §6.1).
 */
export const lookAgainMs = 60_000;

/** The look of the site at the last start, for the time until the node answers: the page does not change its colours then. */
export const rememberedSkin = (storage: Pick<OperationPlatform['storage'], 'get'>): SkinName =>
  knownSkin(storage.get(key));

/** Its own colours, which go with it. What cannot be read is none. */
export function rememberedColours(storage: Pick<OperationPlatform['storage'], 'get'>): OwnColours {
  try {
    return (JSON.parse(storage.get(coloursKey) ?? '{}') as OwnColours | null) ?? {};
  } catch {
    return {};
  }
}

/** Shows the whole program, the sign-in page too, in the look of the site (`system/info`, spec UIC §9.1). */
export function SiteLook() {
  const { platform } = useOperation();
  const { data } = useSiteInfo({ refetchInterval: lookAgainMs });
  const skin = data === undefined ? undefined : knownSkin(data.appearance?.skin);
  const colours = JSON.stringify(data?.appearance?.colours ?? {});
  useEffect(() => {
    if (skin !== undefined) {
      applySkin(skin, JSON.parse(colours) as OwnColours);
      platform.storage.set(key, skin);
      platform.storage.set(coloursKey, colours);
    }
  }, [skin, colours, platform]);
  return null;
}
