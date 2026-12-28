import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { num, pictureSize } from '@watchpoint/operation/synoptics';
import { useEffect, useId, useRef, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { uploadFile } from '../shared/uploadFile.ts';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import type { NewElement } from './drawing.ts';

/** What the category `synoptic.plan` takes as a picture (spec FIL §6): the server looks into the file and cleans an SVG. */
const kinds = ['image/png', 'image/jpeg', 'image/svg+xml'];
const largest = 50 * 1024 * 1024;

/** The box as drawn, or as much of it as the picture fills with its own proportions. */
async function fitted(element: NewElement, file: File): Promise<NewElement> {
  try {
    const { width, height } = await pictureSize(file);
    const [w, h] = [num(element.w, 0), num(element.h, 0)];
    const scale = Math.min(w / width, h / height);
    const side = (length: number) => Math.max(1, Math.round(length * scale * 100) / 100);
    return scale > 0 && Number.isFinite(scale) ? { ...element, w: side(width), h: side(height) } : element;
  } catch {
    // Its size cannot be told here: it is pulled into shape on the plan.
    return element;
  }
}

/** Asks for the picture of a new image, and sends it to the files of the server. */
export function ImageDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const { api } = useOperation();
  const field = useId();
  const [file, setFile] = useState<File>();
  const [error, setError] = useState<unknown>();
  const [part, setPart] = useState<number>();
  /** Sent and complete, while the plan cannot be changed. */
  const [stored, setStored] = useState<NewElement>();
  const sending = useRef<AbortController>(undefined);
  const locked = useRef(disabled);
  useEffect(() => {
    locked.current = disabled;
  }, [disabled]);
  // Closed or gone: nothing is sent any more, and the server is told.
  useEffect(
    () => () => {
      sending.current?.abort();
    },
    [],
  );
  const wrong = file !== undefined && (!kinds.includes(file.type) || file.size > largest || file.size === 0);

  const send = async (picture: File) => {
    const stop = new AbortController();
    sending.current = stop;
    setError(undefined);
    setPart(0);
    try {
      const sent = { content: picture, name: picture.name, category: 'synoptic.plan', contentType: picture.type };
      const id = await uploadFile(api, sent, setPart, stop.signal);
      const placed = await fitted(element, picture);
      const complete = { ...placed, file: id };
      if (stop.signal.aborted) {
        return;
      }
      if (locked.current) {
        // The lock was lost meanwhile: it is added when the plan can be changed again, without sending it anew.
        setStored(complete);
        setPart(undefined);
      } else {
        onAdd(complete);
      }
    } catch (failure) {
      if (!stop.signal.aborted) {
        setError(failure);
        setPart(undefined);
      }
    }
  };
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newImage')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={file !== undefined && !wrong && part === undefined}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        if (stored !== undefined) {
          onAdd(stored);
        } else if (file !== undefined) {
          void send(file);
        }
      }}
    >
      <label htmlFor={field}>{t('config.synoptics.draw.picture')}</label>
      <input
        id={field}
        type="file"
        accept={kinds.join()}
        className={fieldClass}
        disabled={part !== undefined}
        onChange={(event) => {
          setFile(event.target.files?.[0]);
          setStored(undefined);
          setError(undefined);
        }}
      />
      {wrong ? <p role="alert">{t('config.synoptics.draw.noPicture')}</p> : null}
      {error === undefined ? null : <PageError error={error} />}
      {part === undefined ? null : (
        <progress aria-label={t('config.synoptics.draw.sending')} className="w-full" max={1} value={part} />
      )}
    </AddDialog>
  );
}
