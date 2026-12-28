import { createContext } from 'react';
import type { Size } from './commands.ts';

/** Why a PDF gives no picture: it needs a password, cannot be read, a page cannot be drawn, there is no memory for it, or it is too much to send. */
export type PdfProblem = 'locked' | 'broken' | 'page' | 'memory' | 'heavy';

export class PdfError extends Error {
  readonly problem: PdfProblem;
  constructor(problem: PdfProblem) {
    super(problem);
    this.name = 'PdfError';
    this.problem = problem;
  }
}

export interface PdfPageFacts extends Size {
  /** Remarks and form fields of the page: they are not drawn. */
  readonly left: number;
}

export interface PdfFile {
  readonly pages: number;
  /** A page as it is seen, turned and cut, in points: 72 are an inch. */
  page(number: number): Promise<PdfPageFacts>;
  /** The page on white, as a PNG of this many pixels. */
  draw(number: number, size: Size, signal: AbortSignal): Promise<Blob>;
  /** Ends the worker and gives its memory back. */
  close(): void;
}

export type PdfOpener = (file: Blob) => Promise<PdfFile>;

/** Where a PDF is opened: the reader is large and is loaded when the first one is chosen. Tests give their own. */
export const PdfContext = createContext<PdfOpener>(async (file) => (await import('./pdfReader.ts')).openPdf(file));

/** What the server takes (spec SYN §6). */
const mostPixels = 100_000_000;
const longestSide = 30_000;
/** How long the long side is that is first offered: readable when it is seen closely, and far from what is too much. */
const offeredSide = 8_000;

export const pixelsOf = (page: Size, dpi: number): Size => ({
  width: Math.max(1, Math.round((page.width * dpi) / 72)),
  height: Math.max(1, Math.round((page.height * dpi) / 72)),
});

export const mayBeDrawn = ({ width, height }: Size) =>
  width * height <= mostPixels && Math.max(width, height) <= longestSide;

/** The resolution that is offered first, a round number. */
export const offeredDpi = (page: Size) => {
  const exact = (offeredSide * 72) / Math.max(page.width, page.height);
  return Math.max(1, exact < 10 ? Math.floor(exact) : Math.floor(exact / 10) * 10);
};
