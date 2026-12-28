import { useT } from '@watchpoint/i18n';
import { useContext, useEffect, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import {
  mayBeDrawn,
  offeredDpi,
  PdfContext,
  PdfError,
  pixelsOf,
  type PdfFile,
  type PdfPageFacts,
  type PdfProblem,
} from './pdf.ts';

/** The preview fits in a square of this many pixels. */
const previewSide = 320;

const problemOf = (failure: unknown): PdfProblem => (failure instanceof PdfError ? failure.problem : 'broken');

/** The page of a PDF that is chosen, and its resolution. What is known of another file or page is not used. */
export function usePdfPage(file: File | undefined) {
  const open = useContext(PdfContext);
  const [opened, setOpened] = useState<{ readonly file: File; readonly pdf: PdfFile }>();
  const [seen, setSeen] = useState<{
    readonly pdf: PdfFile;
    readonly number: number;
    readonly facts: PdfPageFacts;
    readonly preview: string;
  }>();
  const [failed, setFailed] = useState<{ readonly of: unknown; readonly number?: number; readonly why: PdfProblem }>();
  const [chosen, setChosen] = useState<{ readonly file: File; readonly number: string; readonly dpi?: string }>();
  useEffect(() => {
    if (file === undefined) {
      return undefined;
    }
    let gone = false;
    let pdf: PdfFile | undefined;
    open(file).then(
      (found) => {
        if (gone) {
          found.close();
        } else {
          pdf = found;
          setOpened({ file, pdf });
        }
      },
      (failure: unknown) => {
        if (!gone) {
          setFailed({ of: file, why: problemOf(failure) });
        }
      },
    );
    return () => {
      gone = true;
      pdf?.close();
    };
  }, [file, open]);

  const pdf = file !== undefined && opened?.file === file ? opened.pdf : undefined;
  const mine = file !== undefined && chosen?.file === file ? chosen : undefined;
  const written = mine?.number ?? '1';
  const number =
    pdf !== undefined && /^\d{1,6}$/.test(written) && Number(written) >= 1 && Number(written) <= pdf.pages
      ? Number(written)
      : undefined;
  useEffect(() => {
    if (pdf === undefined || number === undefined) {
      return undefined;
    }
    const stop = new AbortController();
    let preview: string | undefined;
    void (async () => {
      try {
        const facts = await pdf.page(number);
        const scale = previewSide / Math.max(facts.width, facts.height);
        const size = {
          width: Math.max(1, Math.round(facts.width * scale)),
          height: Math.max(1, Math.round(facts.height * scale)),
        };
        const picture = await pdf.draw(number, size, stop.signal);
        if (!stop.signal.aborted) {
          preview = URL.createObjectURL(picture);
          setSeen({ pdf, number, facts, preview });
        }
      } catch (failure) {
        if (!stop.signal.aborted) {
          setFailed({ of: pdf, number, why: problemOf(failure) });
        }
      }
    })();
    return () => {
      stop.abort();
      if (preview !== undefined) {
        URL.revokeObjectURL(preview);
      }
    };
  }, [pdf, number]);

  const page = pdf !== undefined && seen?.pdf === pdf && seen.number === number ? seen : undefined;
  const dpi = mine?.dpi ?? (page === undefined ? '' : String(offeredDpi(page.facts)));
  const size =
    page !== undefined && /^\d{1,5}$/.test(dpi) && Number(dpi) > 0 ? pixelsOf(page.facts, Number(dpi)) : undefined;
  const problem =
    failed !== undefined &&
    (failed.number === undefined ? failed.of === file : failed.of === pdf && failed.number === number)
      ? failed.why
      : undefined;
  return {
    pdf,
    written,
    number,
    page,
    dpi,
    size,
    problem,
    choose(change: { readonly number?: string; readonly dpi?: string }) {
      if (file !== undefined) {
        // The resolution that was written stays for another page.
        setChosen({ file, number: written, ...(mine?.dpi === undefined ? {} : { dpi: mine.dpi }), ...change });
      }
    },
    /** Draws the page as a file to be sent; nothing while something is missing or too large. */
    draw:
      file === undefined || pdf === undefined || number === undefined || size === undefined || !mayBeDrawn(size)
        ? undefined
        : async (signal: AbortSignal) => {
            const name = `${file.name.replace(/\.pdf$/i, '')} ${String(number)}.png`;
            return new File([await pdf.draw(number, size, signal)], name, { type: 'image/png' });
          },
  };
}

export function PdfPage({ of, disabled }: { of: ReturnType<typeof usePdfPage>; disabled: boolean }) {
  const t = useT('app');
  const { pdf, page, size } = of;
  if (of.problem !== undefined) {
    return <p role="alert">{t(`config.synoptics.background.pdf.${of.problem}`)}</p>;
  }
  if (pdf === undefined) {
    return <p role="status">{t('config.synoptics.background.pdf.opening')}</p>;
  }
  return (
    <div className="flex flex-wrap gap-3">
      <div className="flex min-w-48 flex-1 flex-col gap-2">
        <label className="flex flex-col gap-1">
          {t('config.synoptics.background.pdf.number', { count: pdf.pages })}
          <input
            type="number"
            min={1}
            max={pdf.pages}
            className={fieldClass}
            disabled={disabled}
            aria-invalid={of.number === undefined}
            value={of.written}
            onChange={(event) => {
              of.choose({ number: event.target.value });
            }}
          />
        </label>
        <label className="flex flex-col gap-1">
          {t('config.synoptics.background.pdf.dpi')}
          <input
            type="number"
            min={1}
            className={fieldClass}
            disabled={disabled || page === undefined}
            aria-invalid={page !== undefined && (size === undefined || !mayBeDrawn(size))}
            value={of.dpi}
            onChange={(event) => {
              of.choose({ dpi: event.target.value });
            }}
          />
        </label>
        {size === undefined ? null : mayBeDrawn(size) ? (
          <p role="status">{t('config.synoptics.background.pdf.pixels', { ...size })}</p>
        ) : (
          <p role="alert">{t('config.synoptics.background.pdf.tooLarge', { ...size })}</p>
        )}
        {page === undefined || page.facts.left === 0 ? null : (
          <p role="status">{t('config.synoptics.background.pdf.left', { count: page.facts.left })}</p>
        )}
      </div>
      {page === undefined ? null : (
        <img
          src={page.preview}
          alt={t('config.synoptics.background.pdf.preview', { number: page.number })}
          className="max-h-80 max-w-full self-start border border-wp-border"
        />
      )}
    </div>
  );
}
