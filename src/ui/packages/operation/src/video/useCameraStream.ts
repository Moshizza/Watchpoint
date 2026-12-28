import { useApiQuery } from '@watchpoint/api-client/react';
import type { RefObject } from 'react';
import type { StreamProfile } from './profile.ts';
import { useProfile } from './usePicture.ts';
import type { StreamChoice } from './wall.ts';

/** What a camera can do (`GET /video/cameras/{id}/capabilities`, VID §11), as far as the screens use it. */
interface CameraCapabilities {
  subStream: boolean;
  playback: boolean;
}

/** What a camera can do, and the stream for its picture; undefined until both the size and the camera are known. */
export function useCameraStream(
  camera: string,
  picture: RefObject<HTMLElement | null>,
  zoom = 1,
  choice: StreamChoice = 'auto',
) {
  const bySize = useProfile(picture, zoom);
  const { data, isPending } = useApiQuery<CameraCapabilities>(
    '/api/v1/video/cameras/{id}/capabilities',
    { path: { id: camera } },
    { retry: false, staleTime: 300_000 },
  );
  const choosable = data?.subStream === true;
  // A camera that cannot be asked now says why in the player.
  const wanted: StreamProfile | undefined = !choosable ? 'main' : choice === 'auto' ? bySize : choice;
  return {
    choosable,
    playback: data?.playback === true,
    profile: isPending || bySize === undefined ? undefined : wanted,
  };
}
