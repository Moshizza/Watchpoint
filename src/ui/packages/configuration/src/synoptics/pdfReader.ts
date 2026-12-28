import { AnnotationMode, getDocument, PDFWorker, version, type PDFDocumentProxy } from 'pdfjs-dist';
import Worker from 'pdfjs-dist/build/pdf.worker.mjs?worker';
import { PdfError, type PdfFile } from './pdf.ts';

/** Where the desktop bundle has what the reader fetches by name (`pdfFiles` in its `vite.config.ts`). */
const filesAt = () => new URL(`${import.meta.env.BASE_URL}assets/pdfjs-${version}/`, document.baseURI).href;

/** Marks that are seen on a page beside its content: links and the windows of remarks are not. */
const unseen = new Set(['Link', 'Popup']);

/** A canvas that has its memory: a browser that refuses it says nothing and gives a white picture. */
function canvasOf(width: number, height: number): HTMLCanvasElement {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext('2d', { willReadFrequently: true });
  try {
    if (context !== null) {
      context.fillStyle = '#ff0000';
      context.fillRect(width - 1, height - 1, 1, 1);
      if (context.getImageData(width - 1, height - 1, 1, 1).data[0] === 255) {
        return canvas;
      }
    }
  } catch {
    // Said below.
  }
  free(canvas);
  throw new PdfError('memory');
}

/** Gives the memory of a canvas back now, not when it is collected. */
function free(canvas: HTMLCanvasElement) {
  canvas.width = 0;
  canvas.height = 0;
}

/**
 * Reads a PDF (spec SYN §9.3). A PDF is not trusted: it is read in a worker, nothing in it runs, and links, remarks and
 * form fields are not drawn. The decoders are those in JavaScript: the content policy of the page refuses WebAssembly.
 */
export async function openPdf(file: Blob): Promise<PdfFile> {
  const data = new Uint8Array(await file.arrayBuffer());
  const port = new Worker();
  // Its types know no port, though the reader takes one.
  const worker = new PDFWorker({ port } as unknown as ConstructorParameters<typeof PDFWorker>[0]);
  const at = filesAt();
  const task = getDocument({
    data,
    worker,
    enableXfa: false,
    useWasm: false,
    wasmUrl: `${at}wasm/`,
    cMapUrl: `${at}cmaps/`,
    standardFontDataUrl: `${at}standard_fonts/`,
  });
  const close = () => {
    void task.destroy().catch(() => undefined);
    worker.destroy();
    port.terminate();
  };
  // A worker that does not start answers nothing.
  const lost = new Promise<never>((_, reject) => {
    port.addEventListener('error', () => {
      reject(new PdfError('broken'));
    });
  });
  lost.catch(() => undefined);
  let pdf: PDFDocumentProxy;
  try {
    pdf = await Promise.race([task.promise, lost]);
  } catch (failure) {
    close();
    throw new PdfError((failure as Error).name === 'PasswordException' ? 'locked' : 'broken');
  }
  return {
    pages: pdf.numPages,
    async page(number) {
      try {
        const page = await pdf.getPage(number);
        const { width, height } = page.getViewport({ scale: 1 });
        const marks = (await page.getAnnotations()) as { subtype?: string; hidden?: boolean }[];
        return {
          width,
          height,
          left: marks.filter((mark) => !unseen.has(mark.subtype ?? '') && mark.hidden !== true).length,
        };
      } catch {
        throw new PdfError('page');
      }
    },
    async draw(number, size, signal) {
      signal.throwIfAborted();
      const canvas = canvasOf(size.width, size.height);
      try {
        const page = await pdf.getPage(number);
        const own = page.getViewport({ scale: 1 });
        const viewport = page.getViewport({ scale: size.width / own.width });
        const drawing = page.render({
          canvas,
          viewport,
          background: '#ffffff',
          annotationMode: AnnotationMode.DISABLE,
        });
        const stop = () => {
          drawing.cancel();
        };
        signal.addEventListener('abort', stop);
        try {
          await Promise.race([drawing.promise, lost]);
        } catch {
          signal.throwIfAborted();
          throw new PdfError('page');
        } finally {
          signal.removeEventListener('abort', stop);
          page.cleanup();
        }
        const png = await new Promise<Blob | null>((resolve) => {
          canvas.toBlob(resolve, 'image/png');
        });
        signal.throwIfAborted();
        if (png === null) {
          throw new PdfError('memory');
        }
        return png;
      } finally {
        free(canvas);
      }
    },
    close,
  };
}
