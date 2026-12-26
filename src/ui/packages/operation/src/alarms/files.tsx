import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import { ProblemToast } from '@watchpoint/ui';
import { useEffect, useRef, useState } from 'react';
import { useAlarmText } from './text.ts';

/** What a comment may have (ALM §7.5, FIL §4). The server checks the same again. */
export const maxFiles = 10;
export const maxFileBytes = 20 * 1024 * 1024;
export const photoTypes = ['image/png', 'image/jpeg'];
export const fileTypes = [...photoTypes, 'application/pdf'];

/** Whether an answer to a photo step names a file; answers of before that have the name of the photo. */
export const isFileId = (value: string) => /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value);

/** Why a file cannot be attached, before it is sent. */
export const refusalOf = (file: File): 'type' | 'size' | undefined =>
  !fileTypes.includes(file.type) ? 'type' : file.size > maxFileBytes ? 'size' : undefined;

/**
 * Sends the files of a comment for its alarm, one after the other. A file that was sent is not sent again when the
 * comment is tried once more.
 */
export function useSendFiles(alarmId: string) {
  const api = useApiClient();
  const sent = useRef(new WeakMap<File, string>());
  return async (files: readonly File[], onFile: (n: number) => void): Promise<string[]> => {
    const ids: string[] = [];
    for (const [index, file] of files.entries()) {
      let id = sent.current.get(file);
      if (id === undefined) {
        onFile(index + 1);
        const target = `ownerModule=alarms&entityType=alarm&entityId=${encodeURIComponent(alarmId)}&role=attachment`;
        const stored = await api.upload(`/api/v1/files?category=alarm.attachment&${target}`, file);
        id = (stored as { id: string }).id;
        sent.current.set(file, id);
      }
      ids.push(id);
    }
    return ids;
  };
}

interface StoredFile {
  id: string;
  name: string;
  contentType: string;
}

const small = 'rounded border border-wp-border px-1 text-xs';

/** One file of a comment or an answer: a picture is shown in place, every file can be saved. */
export function AttachedFile({ id }: { id: string }) {
  const { t, errorText } = useAlarmText();
  const api = useApiClient();
  const file = useApiQuery<StoredFile>('/api/v1/files/{id}', { path: { id } }, { staleTime: 300_000 });
  const [picture, setPicture] = useState<string>();
  const [busy, setBusy] = useState(false);
  useEffect(
    () => () => {
      if (picture !== undefined) {
        URL.revokeObjectURL(picture);
      }
    },
    [picture],
  );
  if (file.error !== null) {
    return (
      <span className="text-xs text-wp-text-muted" data-testid="timeline-file-gone">
        {file.error.code === 'files.file.not_found' ? t('alarms.files.gone') : errorText(file.error)}
      </span>
    );
  }
  if (file.data === undefined) {
    return <span className="text-xs text-wp-text-muted">{t('alarms.loading')}</span>;
  }
  const { name, contentType } = file.data;

  /** The bytes come with the user's token, so that they have no address of their own. */
  const fetched = async (done: (url: string) => void) => {
    setBusy(true);
    try {
      const { blob } = await api.download('GET', `/api/v1/files/${encodeURIComponent(id)}/content`);
      done(URL.createObjectURL(blob));
    } catch (error) {
      ProblemToast.error(errorText(error as { code: string }));
    } finally {
      setBusy(false);
    }
  };
  const save = (url: string) => {
    const link = document.createElement('a');
    link.href = url;
    link.download = name;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
  };
  return (
    <span className="flex flex-col gap-1">
      <span className="flex flex-wrap items-center gap-1 text-sm">
        <bdi data-testid="timeline-file-name">{name}</bdi>
        {contentType.startsWith('image/') ? (
          <button
            type="button"
            data-testid="timeline-file-show"
            aria-expanded={picture !== undefined}
            aria-label={t(picture === undefined ? 'alarms.files.showName' : 'alarms.files.hideName', { name })}
            className={small}
            disabled={busy}
            onClick={() => (picture === undefined ? void fetched(setPicture) : setPicture(undefined))}
          >
            {t(picture === undefined ? 'alarms.files.show' : 'alarms.files.hide')}
          </button>
        ) : null}
        <button
          type="button"
          data-testid="timeline-file-save"
          aria-label={t('alarms.files.saveName', { name })}
          className={small}
          disabled={busy}
          onClick={() => void fetched(save)}
        >
          {t('alarms.files.save')}
        </button>
      </span>
      {picture === undefined ? null : (
        <img src={picture} alt={name} data-testid="timeline-file-picture" className="max-h-96 max-w-full self-start" />
      )}
    </span>
  );
}

/** The files of a comment. */
export function AttachedFiles({ ids }: { ids: readonly string[] }) {
  const { t } = useAlarmText();
  return ids.length === 0 ? null : (
    <ul aria-label={t('alarms.files.title')} data-testid="timeline-files" className="flex flex-col gap-1">
      {ids.map((id) => (
        <li key={id}>
          <AttachedFile id={id} />
        </li>
      ))}
    </ul>
  );
}
