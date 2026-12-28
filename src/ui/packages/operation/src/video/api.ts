import type { ApiClient, components } from '@watchpoint/api-client';

type Schemas = components['schemas'];
/** The generated types leave a time open (`unknown`); in the answers it is a text. The names stay those of the service. */
type WithTimes<T, K extends keyof T> = Omit<T, K> & Record<K, string>;

/** What a camera can do (`GET /video/cameras/{id}/capabilities`, VID §11). */
export type CameraCapabilities = Schemas['VideoCapabilitiesDto'];
export type VideoRange = WithTimes<Schemas['VideoRange'], 'from' | 'to'>;
export type VideoBookmark = WithTimes<Schemas['VideoBookmark'], 'at'>;
/** `GET /video/cameras/{id}/timeline`. */
export type RecordingTimeline = Omit<Schemas['TimelineDto'], 'recordings' | 'motion' | 'bookmarks'> & {
  recordings: VideoRange[];
  motion: VideoRange[];
  bookmarks: VideoBookmark[];
};
/** A picture that was stored. */
export type StoredPicture = WithTimes<Schemas['PictureDto'], 'createdAt'>;
export type CameraExport = Omit<WithTimes<Schemas['ExportDto'], 'from' | 'to' | 'requestedAt'>, 'finishedAt'> & {
  finishedAt: string | null;
};
/** An operation of a camera that moves (VID §7); what is not said is left out. */
export type PtzRequest = Pick<Schemas['PtzRequest'], 'action'> & {
  [K in Exclude<keyof Schemas['PtzRequest'], 'action'>]?: NonNullable<Schemas['PtzRequest'][K]>;
};
export type PresetList = Schemas['PresetListDto'];

/** The answer to a request for live video, a recording or a connection that moves a camera. */
type Ticket = Pick<Schemas['StreamTicketDto'] | Schemas['PtzTicketDto'], 'wsUrl'>;

/** Asks for a ticket. The address with it goes to the connection only: not into a cache, a state or a log. */
export async function requestAddress(
  api: Pick<ApiClient, 'request'>,
  baseUrl: string,
  path: string,
  body?: object,
): Promise<string> {
  const { wsUrl } = (await api.request('POST', path, body === undefined ? {} : { body })) as Ticket;
  const address = new URL(wsUrl, baseUrl);
  address.protocol = address.protocol === 'https:' ? 'wss:' : 'ws:';
  return address.href;
}
