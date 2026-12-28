import type { ApiClient } from '@watchpoint/api-client';

const contentOf = (id: string) => `/api/v1/files/${encodeURIComponent(id)}/content`;

/** The bytes come with the token of the person: a file has no address that another one could open. */
export const fetchFile = async (api: Pick<ApiClient, 'download'>, id: string): Promise<Blob> =>
  (await api.download('GET', contentOf(id))).blob;

/**
 * Lets the browser, or the shell of the desktop, write a file of the node to the disk by itself: however large it is, it does not go through the
 * memory of the page. The address is good for one download (spec FIL §6.6), and is kept nowhere.
 */
export async function saveFile(api: Pick<ApiClient, 'request'>, id: string, name: string): Promise<void> {
  const { url } = (await api.request('POST', `/api/v1/files/${encodeURIComponent(id)}/ticket`)) as { url: string };
  follow(url, name);
}

function follow(url: string, name: string): void {
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
}

/** Hands a picture of the page to the browser, or to the shell of the desktop, to be saved. */
export function saveBlob(blob: Blob, name: string): void {
  const url = URL.createObjectURL(blob);
  follow(url, name);
  setTimeout(() => {
    URL.revokeObjectURL(url);
  }, 60_000);
}
