import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { BareButton, Button, Message, TextInput } from '@watchpoint/ui';
import { useEffect, useRef, useState } from 'react';
import { MoreFound } from '../shared/MoreFound.tsx';
import { useErrorText } from '../shared/errors.ts';
import { deviceTitle, type DeviceRow } from '../shared/names.ts';
import type { Page } from '../shared/queries.ts';

/** Chooses the camera of a tile by its name: the way without dragging. */
export function CameraPicker(props: { onPick(id: string): void; onCancel(): void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const errorText = useErrorText();
  const input = useRef<HTMLInputElement>(null);
  const [text, setText] = useState('');
  const [asked, setAsked] = useState('');
  useEffect(() => {
    input.current?.focus();
  }, []);
  useEffect(() => {
    const timer = setTimeout(() => {
      setAsked(text.trim());
    }, 250);
    return () => {
      clearTimeout(timer);
    };
  }, [text]);
  const cameras = useApiQuery<Page<DeviceRow>>('/api/v1/devices', {
    query: { capability: 'video', limit: 50, sort: 'name', ...(asked === '' ? {} : { text: asked }) },
  });
  return (
    <div
      role="group"
      aria-label={t('video.wall.pick')}
      className="absolute inset-0 z-10 flex flex-col gap-2 overflow-hidden bg-wp-surface p-2 text-sm"
    >
      <div className="flex gap-2">
        <TextInput
          ref={input}
          type="search"
          aria-label={t('video.wall.search')}
          placeholder={t('video.wall.search')}
          size="sm"
          className="min-w-0 flex-1"
          value={text}
          onChange={(event) => {
            setText(event.target.value);
          }}
          onKeyDown={(event) => {
            if (event.key === 'Escape') {
              props.onCancel();
            }
          }}
        />
        <Button size="sm" onClick={props.onCancel}>
          {t('dialog.cancel')}
        </Button>
      </div>
      {cameras.error !== null ? (
        <Message tone="error">{errorText(cameras.error).title}</Message>
      ) : cameras.data?.items.length === 0 ? (
        <p role="status">{t('video.wall.none')}</p>
      ) : (
        <ul className="min-h-0 flex-1 overflow-y-auto">
          {cameras.data?.items.map((camera) => (
            <li key={camera.id}>
              <BareButton
                className="min-h-9 w-full truncate rounded px-3 text-start -outline-offset-2 hover:bg-wp-surface-raised"
                onClick={() => {
                  props.onPick(camera.id);
                }}
              >
                {deviceTitle(camera, culture)}
              </BareButton>
            </li>
          ))}
          <li>
            <MoreFound more={cameras.data?.nextCursor != null} />
          </li>
        </ul>
      )}
    </div>
  );
}
