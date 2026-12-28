import { useQueryClient } from '@tanstack/react-query';
import { useApiMutation } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { useId, useState } from 'react';
import { inputClass } from '../auth/styles.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { AskDialog } from './AskDialog.tsx';

/** Marks a moment of a recording at the recorder (spec VID §10). */
export function BookmarkDialog(props: { camera: string; cameraName: string; at: number; onClose(): void }) {
  const { camera, at, onClose } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const client = useQueryClient();
  const id = useId();
  const [text, setText] = useState('');
  const create = useApiMutation<unknown>('POST', '/api/v1/video/cameras/{id}/bookmarks');
  const time = new Intl.DateTimeFormat(culture, { dateStyle: 'medium', timeStyle: 'medium', timeZone }).format(at);
  return (
    <AskDialog
      title={t('video.bookmark.title')}
      description={t('video.bookmark.where', { camera: props.cameraName, time })}
      confirmLabel={t('video.bookmark.set')}
      confirmDisabled={text.trim() === '' || create.isPending}
      error={create.error}
      onClose={onClose}
      onAsk={() => {
        create.mutate(
          { params: { path: { id: camera } }, body: { at: new Date(at).toISOString(), text: text.trim() } },
          {
            onSuccess: () => {
              void client.invalidateQueries({ queryKey: ['video.timeline', camera] });
              onClose();
            },
          },
        );
      }}
    >
      <label htmlFor={id} className="text-sm font-medium">
        {t('video.bookmark.text')}
      </label>
      <input
        id={id}
        className={inputClass}
        maxLength={500}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
        }}
      />
    </AskDialog>
  );
}
