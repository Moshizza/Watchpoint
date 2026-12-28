import 'vitest-canvas-mock';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import type { Handler } from '@watchpoint/operation/testing';
import axe from 'axe-core';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { planContent, planServer, renderPlans } from '../test-support/plans.tsx';
import { largestPicture } from './ImageDialog.tsx';
import { mayBeDrawn, offeredDpi, PdfContext, PdfError, pixelsOf, type PdfFile, type PdfOpener } from './pdf.ts';

let sent: string[];
const routes: Record<string, Handler> = {
  'POST /api/v1/files/uploads': ({ body }) => {
    const { name, contentType } = body as { name: string; contentType: string };
    sent.push(`${name} ${contentType}`);
    return { uploadId: 'u1', chunkSize: 1024 };
  },
  'PUT /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
  'POST /api/v1/files/uploads/{id}/complete': () => ({ id: 'f-plan' }),
  'DELETE /api/v1/files/uploads/{id}': () => new Response(null, { status: 204 }),
  'POST /api/v1/synoptics/backgrounds': () => ({ jobId: 'j1' }),
  'GET /api/v1/jobs/{id}': () => ({
    status: 'succeeded',
    result: { file: 'f-tiles', kind: 'tiles', width: 8000, height: 4000 },
  }),
  'GET /api/v1/synoptics/tiles/{id}': () => ({ width: 8000, height: 4000, tileSize: 512, levels: 5 }),
};
const png = (size = 3) => new Blob([new Uint8Array(size)], { type: 'image/png' });

/** A PDF of two pages, the second with remarks. */
function pdfOf(page?: PdfFile['page']) {
  return {
    pages: 2,
    page:
      page ??
      vi.fn<PdfFile['page']>((number) => Promise.resolve({ width: 720, height: 360, left: number === 2 ? 3 : 0 })),
    draw: vi.fn<PdfFile['draw']>(() => Promise.resolve(png())),
    close: vi.fn(),
  };
}

const open = async (opener: PdfOpener) => {
  const canvas = { width: 1000, height: 800 };
  const server = planServer({ p1: { ...planContent('p1', []), canvas } });
  const app = await renderPlans(server, '/config/synoptics/p1', {
    routes,
    extensions: [
      { id: 'fake-pdf', provider: (children) => <PdfContext.Provider value={opener}>{children}</PdfContext.Provider> },
    ],
  });
  await waitFor(() => expect(screen.getByTestId('plan-editor').dataset['editable']).toBe('true'));
  fireEvent.click(screen.getByRole('button', { name: 'Background…' }));
  return { app, server };
};
const dialog = () => within(screen.getByRole('dialog'));
const button = (name: string) => dialog().getByRole<HTMLButtonElement>('button', { name });
const choose = (name = 'level1.pdf') =>
  fireEvent.change(dialog().getByLabelText(/^File/), {
    target: { files: [new File(['%PDF'], name, { type: 'application/pdf' })] },
  });
const type = (label: RegExp, value: string) => fireEvent.change(dialog().getByLabelText(label), { target: { value } });
/** Without the invisible marks around what is put into a text. */
const said = (part: string) =>
  screen
    .getByRole('dialog')
    .textContent.replace(/[\u2066-\u2069]/g, '')
    .includes(part);

beforeEach(() => {
  sent = [];
});

describe('SYN-U-086 a page of a PDF under the plan', () => {
  it('SYN-U-086 offers some 8,000 pixels on the long side and knows what is too much', () => {
    // A0, A4 and a sheet 100 m long.
    for (const [page, dpi] of [
      [{ width: 3370, height: 2384 }, 170],
      [{ width: 595, height: 842 }, 680],
      [{ width: 283_465, height: 800 }, 2],
    ] as const) {
      expect(offeredDpi(page)).toBe(dpi);
      expect(mayBeDrawn(pixelsOf(page, dpi))).toBe(true);
    }
    expect(mayBeDrawn({ width: 10_000, height: 10_000 })).toBe(true);
    expect(mayBeDrawn({ width: 10_001, height: 10_000 })).toBe(false);
    expect(mayBeDrawn({ width: 30_001, height: 1 })).toBe(false);
  });

  it('SYN-U-086 the page and its resolution are chosen; it is drawn once, sent as a PNG, and the document closed', async () => {
    const pdf = pdfOf();
    const opener = vi.fn<PdfOpener>(() => Promise.resolve(pdf));
    const { app, server } = await open(opener);
    expect(opener).not.toHaveBeenCalled();
    choose();
    expect(await dialog().findByRole('img', { name: /Page/ })).toBeDefined();
    expect(said('8,000 × 4,000 pixels')).toBe(true);
    expect(said('not shown')).toBe(false);
    expect(dialog().getByRole<HTMLInputElement>('checkbox', { name: /White ground/ }).checked).toBe(true);
    expect((await axe.run(screen.getByRole('dialog'))).violations).toEqual([]);

    type(/^Page/, '2');
    await waitFor(() => expect(said('3 remarks or form fields on this page are not shown.')).toBe(true));
    type(/^Resolution/, '2900');
    expect(dialog().getByRole('alert').textContent).toMatch(/too many/);
    expect(button('Send').disabled).toBe(true);
    type(/^Resolution/, '100');
    expect(said('1,000 × 500 pixels')).toBe(true);
    type(/^Page/, '3');
    expect(button('Send').disabled).toBe(true);
    type(/^Page/, '2');
    await waitFor(() => expect(button('Send').disabled).toBe(false));
    pdf.draw.mockClear();
    fireEvent.click(button('Send'));
    await dialog().findByRole('group', { name: 'Size of the plan' }, { timeout: 4_000 });
    expect(pdf.draw.mock.calls.map(([number, size]) => [number, size])).toEqual([[2, { width: 1000, height: 500 }]]);
    expect(sent).toEqual(['level1 2.png image/png']);
    expect(pdf.close).toHaveBeenCalledOnce();
    fireEvent.click(button('Apply'));
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(screen.getByTestId('save-status').dataset['status']).toBe('saved'));
    expect((server.writes.at(-1)?.content as { canvas: object }).canvas).toEqual({
      width: 8000,
      height: 4000,
      background: { file: 'f-tiles', kind: 'tiles', ground: 'light' },
    });
    app.unmount();
  });

  it('SYN-U-086 says why there is no picture: password, damaged, page, memory, too much to send', async () => {
    let next: () => Promise<PdfFile> = () => Promise.reject(new PdfError('locked'));
    const { app } = await open(() => next());
    const alert = (text: RegExp) => waitFor(() => expect(dialog().getByRole('alert').textContent).toMatch(text));
    choose();
    await alert(/protected with a password/);
    expect(button('Send').disabled).toBe(true);
    next = () => Promise.reject(new Error('The reader could not be loaded.'));
    choose();
    await alert(/cannot be read/);
    next = () => Promise.resolve(pdfOf(() => Promise.reject(new PdfError('page'))));
    choose();
    await alert(/cannot be drawn/);

    const results: (() => Promise<Blob>)[] = [
      () => Promise.reject(new PdfError('memory')),
      () => Promise.resolve(png(largestPicture + 1)),
    ];
    const pdf = pdfOf();
    next = () => Promise.resolve(pdf);
    choose();
    await dialog().findByRole('img', { name: /Page/ });
    for (const text of [/not enough memory/, /more than 50 MB/]) {
      pdf.draw.mockImplementationOnce(results.shift() as () => Promise<Blob>);
      fireEvent.click(button('Send'));
      await alert(text);
      // The page is still there, for a lower resolution.
      expect(dialog().getByLabelText(/^Resolution/)).toBeDefined();
    }
    expect(sent).toEqual([]);
    app.unmount();
  });

  it('SYN-U-086 closing the dialog stops the drawing and ends the reader, also one that opens afterwards', async () => {
    const pdf = pdfOf();
    let opened: (pdf: PdfFile) => void = () => undefined;
    const late = pdfOf();
    let first = true;
    const { app } = await open(() => {
      if (first) {
        first = false;
        return Promise.resolve(pdf);
      }
      return new Promise((resolve) => {
        opened = resolve;
      });
    });
    choose();
    await dialog().findByRole('img', { name: /Page/ });
    pdf.draw.mockImplementationOnce(() => new Promise(() => undefined));
    fireEvent.click(button('Send'));
    expect(await dialog().findByLabelText('The page is drawn')).toBeDefined();
    const signal = pdf.draw.mock.calls.at(-1)?.[2];
    expect(signal?.aborted).toBe(false);
    fireEvent.click(button('Cancel'));
    expect(signal?.aborted).toBe(true);
    expect(pdf.close).toHaveBeenCalledOnce();

    fireEvent.click(screen.getByRole('button', { name: 'Background…' }));
    choose('other.pdf');
    fireEvent.click(button('Cancel'));
    opened(late);
    await waitFor(() => expect(late.close).toHaveBeenCalledOnce());
    expect(sent).toEqual([]);
    app.unmount();
  });
});
