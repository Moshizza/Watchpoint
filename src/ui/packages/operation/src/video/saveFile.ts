import type { ApiClient } from '@watchpoint/api-client';

const contentOf = (id: string) => `/api/v1/files/${encodeURIComponent(id)}/content`;

/** The bytes come with the token of the person: a file has no address that another one could open. */
export const fetchFile = async (api: Pick<ApiClient, 'download'>, id: string): Promise<Blob> =>
  (await api.download('GET', contentOf(id))).blob;

/** Hands a file to the browser, or to the shell of the desktop, to be saved. */
export function saveBlob(blob: Blob, name: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.click();
  setTimeout(() => {
    URL.revokeObjectURL(url);
  }, 60_000);
}
