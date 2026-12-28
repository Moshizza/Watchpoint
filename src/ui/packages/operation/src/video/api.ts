import type { components } from '@watchpoint/api-client';

type Schemas = components['schemas'];
/** The generated types leave a time open (`unknown`); in the answers it is a text. The names stay those of the service. */
type WithTimes<T, K extends keyof T> = Omit<T, K> & Record<K, string>;

/** What a camera can do (`GET /video/cameras/{id}/capabilities`, VID §11). */
export type CameraCapabilities = Schemas['VideoCapabilitiesDto'];
/** The answer to a request for live video or a recording: used once and kept nowhere. */
export type StreamTicket = Pick<Schemas['StreamTicketDto'], 'wsUrl'>;
export type VideoRange = WithTimes<Schemas['VideoRange'], 'from' | 'to'>;
export type VideoBookmark = WithTimes<Schemas['VideoBookmark'], 'at'>;
/** `GET /video/cameras/{id}/timeline`. */
export type RecordingTimeline = Omit<Schemas['TimelineDto'], 'recordings' | 'motion' | 'bookmarks'> & {
  recordings: VideoRange[];
  motion: VideoRange[];
  bookmarks: VideoBookmark[];
};
