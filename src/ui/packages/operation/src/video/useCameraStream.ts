import { useQueries } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useApiClient } from '@watchpoint/api-client/react';
import type { RefObject } from 'react';
import type { CameraCapabilities } from './api.ts';
import type { StreamProfile } from './profile.ts';
import { useProfile } from './usePicture.ts';
import type { StreamChoice } from './wall.ts';

/** What cameras can do, in their order; undefined for one that is not known. */
export function useCapabilities(cameras: readonly string[]) {
  const api = useApiClient() as Pick<ApiClient, 'request'>;
  return useQueries({
    queries: cameras.map((camera) => ({
      queryKey: ['video.capabilities', camera],
      queryFn: () => api.request('GET', `/api/v1/video/cameras/${camera}/capabilities`) as Promise<CameraCapabilities>,
      retry: false,
      staleTime: 300_000,
    })),
    combine: (results) => ({
      isPending: results.some((result) => result.isPending),
      data: results.map((result) => result.data),
    }),
  });
}

/** The speeds that all these cameras play at. */
export function useSpeeds(cameras: readonly string[]): number[] {
  const { data } = useCapabilities(cameras);
  const [first, ...others] = data.map((can) => can?.playbackSpeeds ?? []);
  const common = (first ?? []).filter((speed) => speed !== 1 && others.every((speeds) => speeds.includes(speed)));
  return [1, ...common].sort((a, b) => a - b);
}

/** What a camera can do, and the stream for its picture; undefined until both the size and the camera are known. */
export function useCameraStream(
  camera: string,
  picture: RefObject<HTMLElement | null>,
  zoom = 1,
  choice: StreamChoice = 'auto',
) {
  const bySize = useProfile(picture, zoom);
  const {
    data: [can],
    isPending,
  } = useCapabilities([camera]);
  const choosable = can?.subStream === true;
  // A camera that cannot be asked now says why in the player.
  const wanted: StreamProfile | undefined = !choosable ? 'main' : choice === 'auto' ? bySize : choice;
  return {
    choosable,
    playback: can?.playback === true,
    profile: isPending || bySize === undefined ? undefined : wanted,
  };
}
