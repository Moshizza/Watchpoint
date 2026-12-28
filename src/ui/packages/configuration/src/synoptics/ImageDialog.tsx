import { useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { filePath, num, pictureSize } from '@watchpoint/operation/synoptics';
import { useEffect, useId, useRef, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { uploadFile } from '../shared/uploadFile.ts';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import type { NewElement } from './drawing.ts';
import { symbolsKey, useSymbols } from './planApi.ts';

/** What the category `synoptic.plan` takes as a picture (spec FIL §6): the server looks into the file and cleans an SVG. */
export const pictureKinds = ['image/png', 'image/jpeg', 'image/svg+xml'];
export const largestPicture = 50 * 1024 * 1024;
/** What `synoptic.symbol` takes: a symbol is small and has sharp edges. */
const symbolKinds = ['image/png', 'image/svg+xml'];
const largestSymbol = 1024 * 1024;

/** The box as drawn, or as much of it as the picture fills with its own proportions. */
async function fitted(element: NewElement, file: Blob): Promise<NewElement> {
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

/** What a symbol of the site looks like. It is shown as a picture only: nothing in an SVG runs. */
function SymbolPreview({ file }: { file: string }) {
  const t = useT('app');
  const { api } = useOperation();
  const [url, setUrl] = useState<string>();
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    let made: string | undefined;
    let gone = false;
    api.download('GET', filePath(file)).then(
      ({ blob }) => {
        if (!gone) {
          made = URL.createObjectURL(blob);
          setUrl(made);
        }
      },
      () => {
        setFailed(true);
      },
    );
    return () => {
      gone = true;
      if (made !== undefined) {
        URL.revokeObjectURL(made);
      }
    };
  }, [api, file]);
  return (
    <span className="flex h-24 items-center justify-center rounded border border-wp-border p-2">
      {url === undefined ? (
        failed ? (
          <span role="status">{t('config.synoptics.symbols.noPreview')}</span>
        ) : null
      ) : (
        <img src={url} alt={t('config.synoptics.symbols.preview')} className="max-h-full max-w-full object-contain" />
      )}
    </span>
  );
}

/** Asks for the picture of a new image, and sends it to the files of the server. */
export function ImageDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const { api } = useOperation();
  const field = useId();
  const [file, setFile] = useState<File>();
  /** One the site has already, by its file. */
  const [known, setKnown] = useState('');
  const [keep, setKeep] = useState(false);
  const library = useSymbols();
  const client = useQueryClient();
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
  const wrong =
    file !== undefined &&
    (!(keep ? symbolKinds : pictureKinds).includes(file.type) ||
      file.size > (keep ? largestSymbol : largestPicture) ||
      file.size === 0);

  /** Puts a picture on the plan: one that is sent, or one the site has. */
  const send = async (picture: File | string) => {
    const stop = new AbortController();
    sending.current = stop;
    setError(undefined);
    setPart(0);
    try {
      let id: string;
      let content: Blob;
      if (typeof picture === 'string') {
        id = picture;
        content = (await api.download('GET', filePath(id))).blob;
      } else {
        const category = keep ? 'synoptic.symbol' : 'synoptic.plan';
        const sent = { content: picture, name: picture.name, category, contentType: picture.type };
        id = await uploadFile(api, sent, setPart, stop.signal);
        content = picture;
        if (keep) {
          void client.invalidateQueries({ queryKey: symbolsKey });
        }
      }
      const placed = await fitted(element, content);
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
      ready={(known !== '' || (file !== undefined && !wrong)) && part === undefined}
      disabled={disabled}
      onClose={onClose}
      onSubmit={() => {
        if (stored !== undefined) {
          onAdd(stored);
        } else if (known !== '') {
          void send(known);
        } else if (file !== undefined) {
          void send(file);
        }
      }}
    >
      {library.data === undefined || library.data.site.length === 0 ? null : (
        <label className="flex flex-col gap-1">
          {t('config.synoptics.symbols.ofSite')}
          <select
            className={fieldClass}
            disabled={part !== undefined}
            value={known}
            onChange={(event) => {
              setKnown(event.target.value);
              setStored(undefined);
              setError(undefined);
            }}
          >
            <option value="">{t('config.synoptics.symbols.none')}</option>
            {library.data.site.map((one, at, all) => {
              const same = (other: typeof one) => other.name === one.name;
              // Two of one name have a number, and the picture below says which is which.
              const number = all.filter(same).length > 1 ? all.slice(0, at).filter(same).length + 1 : undefined;
              return (
                <option key={one.file} value={one.file}>
                  {number === undefined ? one.name : t('config.synoptics.symbols.numbered', { name: one.name, number })}
                </option>
              );
            })}
          </select>
          {known === '' ? null : <SymbolPreview key={known} file={known} />}
        </label>
      )}
      {library.isError ? <p role="status">{t('config.synoptics.symbols.notRead')}</p> : null}
      <label htmlFor={field}>{t('config.synoptics.draw.picture')}</label>
      <input
        id={field}
        type="file"
        accept={pictureKinds.join()}
        className={fieldClass}
        disabled={part !== undefined || known !== ''}
        onChange={(event) => {
          setFile(event.target.files?.[0]);
          setStored(undefined);
          setError(undefined);
        }}
      />
      <label className="flex items-center gap-2">
        <input
          type="checkbox"
          aria-describedby={`${field}-keep`}
          disabled={part !== undefined || known !== ''}
          checked={keep}
          onChange={(event) => {
            setKeep(event.target.checked);
            // What was sent is in the other category.
            setStored(undefined);
          }}
        />
        {t('config.synoptics.symbols.keep')}
      </label>
      <p id={`${field}-keep`} className="text-xs text-wp-text-muted">
        {t('config.synoptics.symbols.keepHint')}
      </p>
      {wrong && known === '' ? (
        <p role="alert">{t(keep ? 'config.synoptics.symbols.noSymbol' : 'config.synoptics.draw.noPicture')}</p>
      ) : null}
      {error === undefined ? null : <PageError error={error} />}
      {part === undefined ? null : (
        <progress aria-label={t('config.synoptics.draw.sending')} className="w-full" max={1} value={part} />
      )}
    </AddDialog>
  );
}
