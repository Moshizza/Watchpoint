import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { num, pictureSize } from '@watchpoint/operation/synoptics';
import { useEffect, useId, useMemo, useRef, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { jobResult } from '../shared/jobs.ts';
import { uploadFile } from '../shared/uploadFile.ts';
import { AddDialog } from './AddDialog.tsx';
import {
  largest,
  sameShape,
  scaleUnder,
  setBackground,
  setPicture,
  tidy,
  type PlanBackground,
  type Size,
} from './commands.ts';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { largestPicture, pictureKinds } from './ImageDialog.tsx';
import { PdfError } from './pdf.ts';
import { PdfPage, usePdfPage } from './PdfPage.tsx';
import { boxesOf } from './picking.ts';

const pdfKind = 'application/pdf';
const kinds = [...pictureKinds, pdfKind];

/** What the job answers (spec SYN §6); an SVG has no size there. */
interface Made extends Partial<{ [K in keyof Size]: number | null }> {
  readonly file: string;
  readonly kind: PlanBackground['kind'];
}

/** The size the plan can take from a picture: its own, or as much as a plan can have. */
async function sizeOf(made: Made, picture: Blob): Promise<Size | undefined> {
  const { width, height } = made;
  try {
    const own =
      typeof width === 'number' && typeof height === 'number' ? { width, height } : await pictureSize(picture);
    const factor = Math.min(1, largest / Math.max(own.width, own.height));
    const size = { width: tidy(own.width * factor), height: tidy(own.height * factor) };
    return size.width > 0 && size.height > 0 ? size : undefined;
  } catch {
    return undefined;
  }
}

/** The background of the plan (spec SYN §9.3): a file is sent, prepared by the server and then chosen with the size of the plan. */
export function BackgroundDialog(props: {
  document: PlanDocument;
  /** The plan cannot be changed now: what was sent stays here. */
  disabled: boolean;
  onApply(command: Command): void;
  onClose(): void;
}) {
  const t = useT('app');
  const { api } = useOperation();
  const { canvas, elements } = props.document;
  const now = canvas['background'] as PlanBackground | null | undefined;
  const field = useId();
  const [opacity, setOpacity] = useState(() => Math.round(num(now?.opacity, 1) * 100));
  const [light, setLight] = useState(now?.ground === 'light');
  const [file, setFile] = useState<File>();
  const [work, setWork] = useState<{ readonly what: 'drawing' | 'sending' | 'preparing'; readonly part: number }>();
  const [error, setError] = useState<unknown>();
  const [ready, setReady] = useState<{ readonly made: Made; readonly size: Size | undefined }>();
  const [asPicture, setAsPicture] = useState(elements.length === 0);
  const going = useRef<AbortController>(undefined);
  /** What was sent already: a second try prepares it again without sending it. */
  const sent = useRef<{ readonly file: File; readonly id: string }>(undefined);
  // Closed or gone: nothing is sent any more, and the server stops too.
  useEffect(
    () => () => {
      going.current?.abort();
    },
    [],
  );
  const wrong = file !== undefined && (!kinds.includes(file.type) || file.size > largestPicture || file.size === 0);

  const isPdf = file?.type === pdfKind && !wrong;
  const pdf = usePdfPage(isPdf ? file : undefined);

  const choose = (picture: File | undefined) => {
    setFile(picture);
    // Most drawings have black lines and no ground, which the dark theme would swallow.
    // A page of a PDF is white by itself: with the ground, the names on it have the colours for white.
    setLight(
      picture === undefined ? now?.ground === 'light' : picture.type === 'image/svg+xml' || picture.type === pdfKind,
    );
    setReady(undefined);
    setError(undefined);
  };
  const prepare = async (from: File) => {
    const stop = new AbortController();
    going.current = stop;
    const { signal } = stop;
    setError(undefined);
    try {
      let picture = from;
      if (isPdf) {
        if (pdf.draw === undefined) {
          return;
        }
        setWork({ what: 'drawing', part: 0 });
        picture = await pdf.draw(signal);
        if (picture.size > largestPicture) {
          throw new PdfError('heavy');
        }
        // From here on it is a picture like any other, and the document is closed.
        setFile(picture);
      }
      setWork({ what: 'sending', part: 0 });
      if (sent.current?.file !== picture) {
        const upload = {
          content: picture,
          name: picture.name,
          category: 'synoptic.plan',
          contentType: picture.type,
        };
        const id = await uploadFile(
          api,
          upload,
          (part) => {
            setWork({ what: 'sending', part });
          },
          signal,
        );
        sent.current = { file: picture, id };
      }
      setWork({ what: 'preparing', part: 0 });
      const { jobId } = (
        await api.send<{ jobId: string }>('POST', '/api/v1/synoptics/backgrounds', {
          body: { fileId: sent.current.id },
        })
      ).body;
      const cancel = () => {
        void api.send('DELETE', `/api/v1/jobs/${encodeURIComponent(jobId)}`).catch(() => undefined);
      };
      if (signal.aborted) {
        cancel();
        return;
      }
      signal.addEventListener('abort', cancel);
      try {
        const progress = (part: number) => {
          setWork({ what: 'preparing', part });
        };
        const made = (await jobResult(api, jobId, progress, signal)) as Made;
        const size = await sizeOf(made, picture);
        signal.throwIfAborted();
        setReady({ made, size });
      } finally {
        signal.removeEventListener('abort', cancel);
      }
    } catch (failure) {
      if (!signal.aborted) {
        setError(failure);
      }
    } finally {
      if (!signal.aborted) {
        setWork(undefined);
      }
    }
  };

  const seen = {
    ...(opacity === 100 ? {} : { opacity: opacity / 100 }),
    ...(light ? { ground: 'light' as const } : {}),
  };
  const size = ready?.size;
  const stretched = size !== undefined && !asPicture && !sameShape(size, canvas);
  /** The elements that would not lie wholly on a plan of the size of the picture. */
  const outside = useMemo(
    () =>
      size === undefined
        ? 0
        : [...boxesOf(props.document).values()].filter(
            (box) => box.left < 0 || box.top < 0 || box.right > size.width || box.bottom > size.height,
          ).length,
    [props.document, size],
  );
  const scaled = num(canvas['scaleMetersPerUnit'], 0) > 0;
  const scale = scaleUnder(props.document, size, asPicture);
  // The error of a job says no numbers, which its text would need.
  const fromJob =
    error instanceof ApiError &&
    error.code.startsWith('synoptics.background.') &&
    Object.keys(error.args ?? {}).length === 0;
  const kept = file === undefined && now !== null && now !== undefined;
  return (
    <AddDialog
      title={t('config.synoptics.background.title')}
      confirm={t(
        file === undefined || ready !== undefined ? 'config.synoptics.apply' : 'config.synoptics.background.send',
      )}
      ready={
        work === undefined &&
        (kept || ready !== undefined || (file !== undefined && !wrong && (!isPdf || pdf.draw !== undefined)))
      }
      disabled={props.disabled}
      onClose={props.onClose}
      onSubmit={() => {
        if (ready !== undefined) {
          const { made } = ready;
          props.onApply(setPicture({ file: made.file, kind: made.kind, ...seen }, size, asPicture));
        } else if (file !== undefined) {
          void prepare(file);
        } else if (kept) {
          props.onApply(setBackground({ file: now.file, kind: now.kind, ...seen }));
        }
      }}
    >
      <div
        role="presentation"
        className="flex flex-col gap-2 rounded border border-dashed border-wp-border p-3"
        onDragOver={(event) => {
          event.preventDefault();
        }}
        onDrop={(event) => {
          event.preventDefault();
          if (work === undefined && event.dataTransfer.files.length > 0) {
            choose(event.dataTransfer.files[0]);
          }
        }}
      >
        <label htmlFor={field}>{t('config.synoptics.background.file')}</label>
        <input
          id={field}
          type="file"
          accept={kinds.join()}
          className={fieldClass}
          disabled={work !== undefined}
          onChange={(event) => {
            choose(event.target.files?.[0]);
          }}
        />
        {file === undefined ? null : <bdi data-testid="background-file">{file.name}</bdi>}
      </div>
      {wrong ? <p role="alert">{t('config.synoptics.background.noFile')}</p> : null}
      {isPdf ? <PdfPage of={pdf} disabled={work !== undefined} /> : null}
      {error === undefined ? null : error instanceof PdfError ? (
        <p role="alert">{t(`config.synoptics.background.pdf.${error.problem}`)}</p>
      ) : fromJob ? (
        <p role="alert" className="text-wp-state-alarm-fg">
          {t('config.synoptics.background.notMade')}
        </p>
      ) : (
        <PageError error={error} />
      )}
      {work === undefined ? null : (
        <label className="flex flex-col gap-1">
          {t(work.what === 'sending' ? 'config.synoptics.draw.sending' : `config.synoptics.background.${work.what}`)}
          <progress className="w-full" max={1} value={work.what === 'drawing' ? undefined : work.part} />
        </label>
      )}
      {size === undefined ? null : (
        <fieldset className="flex flex-col gap-1">
          <legend className="mb-1">{t('config.synoptics.background.size')}</legend>
          {([true, false] as const).map((of) => (
            <label key={String(of)} className="flex items-center gap-2">
              <input
                type="radio"
                name={`${field}-size`}
                checked={asPicture === of}
                onChange={() => {
                  setAsPicture(of);
                }}
              />
              {t(of ? 'config.synoptics.background.asPicture' : 'config.synoptics.background.asPlan', {
                width: of ? size.width : canvas.width,
                height: of ? size.height : canvas.height,
              })}
            </label>
          ))}
          {asPicture && elements.length > 0 ? (
            <p role="status">{t('config.synoptics.background.outside', { count: outside })}</p>
          ) : null}
          {stretched ? <p role="status">{t('config.synoptics.background.stretched')}</p> : null}
        </fieldset>
      )}
      {ready !== undefined && scaled ? (
        <p role="status">
          {scale === undefined
            ? t('config.synoptics.background.scaleGoes')
            : t('config.synoptics.background.scaleStays', { scale: String(scale) })}
        </p>
      ) : null}
      <label className="flex items-center gap-2">
        <input
          type="checkbox"
          checked={light}
          onChange={(event) => {
            setLight(event.target.checked);
          }}
        />
        {t('config.synoptics.background.light')}
      </label>
      <label className="flex flex-col gap-1">
        {t('config.synoptics.background.opacity', { percent: opacity / 100 })}
        <input
          type="range"
          min={10}
          max={100}
          step={5}
          value={opacity}
          onChange={(event) => {
            setOpacity(Number(event.target.value));
          }}
        />
      </label>
      {kept ? (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          disabled={props.disabled}
          onClick={() => {
            props.onApply(setBackground(undefined));
          }}
        >
          {t('config.synoptics.background.remove')}
        </button>
      ) : null}
    </AddDialog>
  );
}
