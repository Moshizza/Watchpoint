import type { ApiClient } from '@watchpoint/api-client';
import { jobResult } from './jobs.ts';

/** `POST /files/uploads` (`UploadDto`, FIL §6.1). */
interface UploadSession {
  uploadId: string;
  chunkSize: number;
  fileId?: string | null;
}

/**
 * Sends a file of any size in pieces (FIL §6.1) and gives its id. `onProgress` gets the part that has arrived, from 0 to 1. What fails is
 * cancelled on the server, so that it takes no space there; so is what `signal` stops, which ends with its reason.
 */
export async function uploadFile(
  api: ApiClient,
  file: { content: Blob; name: string; category: string; contentType: string },
  onProgress?: (part: number) => void,
  signal?: AbortSignal,
): Promise<string> {
  const { content, name, category, contentType } = file;
  signal?.throwIfAborted();
  const session = (
    await api.send<UploadSession>('POST', '/api/v1/files/uploads', {
      body: { name, category, size: content.size, contentType },
    })
  ).body;
  const path = `/api/v1/files/uploads/${encodeURIComponent(session.uploadId)}`;
  try {
    signal?.throwIfAborted();
    for (let first = 0; first < content.size; first += session.chunkSize) {
      const end = Math.min(first + session.chunkSize, content.size);
      await api.send('PUT', path, {
        body: content.slice(first, end),
        headers: { 'Content-Range': `bytes ${first}-${end - 1}/${content.size}` },
      });
      signal?.throwIfAborted();
      onProgress?.(end / content.size);
    }
    const completed = await api.send<{ id?: string; jobId?: string }>('POST', `${path}/complete`);
    signal?.throwIfAborted();
    if (completed.status !== 202) {
      return completed.body.id ?? '';
    }
    // A large file is checked by a job.
    await jobResult(api, completed.body.jobId ?? '', undefined, signal);
    return (await api.send<UploadSession>('GET', path)).body.fileId ?? '';
  } catch (failure) {
    await api.send('DELETE', path).catch(() => undefined);
    throw failure;
  }
}
