import type { ApiClient } from '@watchpoint/api-client';
import { useApiClient } from '@watchpoint/api-client/react';
import { useT } from '@watchpoint/i18n';
import { useEffect, useRef, useState } from 'react';
import { useLocked } from '../shared/locked.ts';
import type { StoredPicture } from './api.ts';
import { AskDialog } from './AskDialog.tsx';
import { fetchFile, saveBlob } from './saveFile.ts';

/** Takes one picture of a camera, now or of its recording, shows it and offers to save it (spec VID §10). */
export function SnapshotDialog(props: { camera: string; cameraName: string; at: number | undefined; onClose(): void }) {
  const { camera, at } = props;
  const t = useT('app');
  const api = useApiClient() as unknown as Pick<ApiClient, 'request' | 'download'>;
  const [taken, setTaken] = useState<{ file: StoredPicture; blob: Blob; url: string }>();
  const [error, setError] = useState<unknown>();
  const [attempt, setAttempt] = useState(0);
  const asked = useRef(-1);
  const here = useRef(false);

  useEffect(() => {
    here.current = true;
    return () => {
      here.current = false;
    };
  }, []);
  const locked = useLocked();
  const close = props.onClose;
  useEffect(() => {
    if (locked) {
      close();
    }
  }, [locked, close]);
  // One picture for each opening: the service counts them, and the audit has a record of each.
  useEffect(() => {
    if (asked.current === attempt) {
      return;
    }
    asked.current = attempt;
    const take = async () => {
      const path = `/api/v1/video/cameras/${camera}`;
      try {
        const file = (await (at === undefined
          ? api.request('POST', `${path}/snapshot`)
          : api.request('POST', `${path}/playback/snapshot`, {
              body: { at: new Date(at).toISOString() },
            }))) as StoredPicture;
        const blob = await fetchFile(api, file.id);
        // Closed meanwhile: nobody would let go of the picture.
        if (here.current) {
          setTaken({ file, blob, url: URL.createObjectURL(blob) });
        }
      } catch (failure) {
        setError(failure);
      }
    };
    void take();
  }, [api, camera, at, attempt]);
  const url = taken?.url;
  useEffect(
    () => () => {
      if (url !== undefined) {
        URL.revokeObjectURL(url);
      }
    },
    [url],
  );

  return (
    <AskDialog
      title={t('video.snapshot.title', { camera: props.cameraName })}
      description={t('video.snapshot.kept')}
      confirmLabel={t(error === undefined ? 'video.snapshot.save' : 'video.retry')}
      cancelLabel={t('video.close')}
      confirmDisabled={taken === undefined && error === undefined}
      error={error}
      onClose={props.onClose}
      onAsk={() => {
        if (taken !== undefined) {
          saveBlob(taken.blob, taken.file.name);
        } else {
          setError(undefined);
          setAttempt(attempt + 1);
        }
      }}
    >
      {taken === undefined ? (
        error === undefined && <p role="status">{t('video.snapshot.taking')}</p>
      ) : (
        <img
          src={taken.url}
          alt={t('video.snapshot.title', { camera: props.cameraName })}
          data-testid="snapshot"
          className="max-h-80 w-full object-contain"
        />
      )}
    </AskDialog>
  );
}
