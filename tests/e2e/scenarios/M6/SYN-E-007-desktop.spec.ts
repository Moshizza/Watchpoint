/**
 * SYN-E-007 — a page of a PDF becomes the background of a plan (spec SYN §9.3), with the reader, its worker and its decoders as the
 * node serves them: a turned page, a cut one and a scanned one, what cannot be read, and a picture near the largest there may be.
 */
import { expect, test, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  newDraft,
  openConfiguration,
  openSection,
  publishDraft,
  reportFailure,
  startNode,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let desktop: Desktop | undefined;

test.beforeEach(async () => {
  desktop = undefined;
  node = await startNode({ seed: 'm1-basic.json' });
});

test.afterEach(async () => {
  if (desktop !== undefined) {
    await reportFailure(desktop, node);
    await desktop.close();
  }
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Pictures of 160 × 80 with a dark left half, as scanners store them: fax (CCITT group 4) and JPEG 2000. */
const fax = Buffer.from('O6gPBf//////////////////////////ABAB', 'base64');
const jpeg2000 = Buffer.from(
  'AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAAAtanAyaAAAABZpaGRyAAAAUAAAAKAAAwcHAAAAAAAPY29scgEAAAAAABAAAAHXanAyY/9P/1EALwAAAAAAoAAAAFAAAAAAAAAAAAAAAKAAAABQAAAAAAAAAAAAAwcBAQcBAQcBAf9SAAwAAAABAAUEBAAB/1wAE0BASEhQSEhQSEhQSEhQSEhQ/2QAJQABQ3JlYXRlZCBieSBPcGVuSlBFRyB2ZXJzaW9uIDIuNS40/5AACgAAAAABUAAB/5PfgIAb6nIHQGxhoRwAUuBgX6jv34CYCTlRsIBo5ITKAYw+a3P+GN6Yb9+AmAk5UbCAaOSEygGMPmtz/hjemG/AfCKAFYh2MC/D6ggAFZGYUuuAMq/D6ggAFZGYUuuAMq/B84gAJo6gEOP/AJ/H2hYAJo6gEP8/vyTK0j3H2hYAJo6gEP8/vyTK0j3B840AQDTBpPv6PeZYkZhIR8/AQEA0xCKPCqYSegIEulcXabXPwEBANMQijwqmEnoCBLpXF2m1wfOTAHN+m0bnd5uzkMpk2G1sLwiTDFrPwHxzfptISP3Rd6uAMZHO5mXFbdfOJRzvm+b5yWvY2Gw1z8B8c36bSEj90XergDGRzuZlxW3XziUc75vm+clr2NhsNeD84wCTujFP8iMCjgGEhL/j9oOAk7oxT/IOf+P2g4CTujFP8g5//9k=',
  'base64',
);

/** A PDF of the objects, the first of which is its catalog. */
function pdfOf(objects: (string | { dictionary: string; data: Buffer })[], trailer = ''): Buffer {
  const parts: Buffer[] = [Buffer.from('%PDF-1.7\n', 'latin1')];
  const at: number[] = [];
  const length = () => parts.reduce((sum, part) => sum + part.length, 0);
  objects.forEach((object, i) => {
    at.push(length());
    const { dictionary, data } =
      typeof object === 'string' ? { dictionary: object, data: undefined } : { ...object, data: object.data };
    parts.push(Buffer.from(`${i + 1} 0 obj\n${dictionary}\n`, 'latin1'));
    if (data !== undefined) {
      parts.push(Buffer.from('stream\n', 'latin1'), data, Buffer.from('\nendstream\n', 'latin1'));
    }
    parts.push(Buffer.from('endobj\n', 'latin1'));
  });
  const start = length();
  const rows = at.map((offset) => `${String(offset).padStart(10, '0')} 00000 n \n`).join('');
  parts.push(
    Buffer.from(
      `xref\n0 ${at.length + 1}\n0000000000 65535 f \n${rows}trailer\n<< /Size ${at.length + 1} /Root 1 0 R ${trailer} >>\nstartxref\n${start}\n%%EOF\n`,
      'latin1',
    ),
  );
  return Buffer.concat(parts);
}

const content = (text: string) => ({ dictionary: `<< /Length ${text.length} >>`, data: Buffer.from(text, 'latin1') });
const image = (filter: string, data: Buffer) => ({
  dictionary: `<< /Type /XObject /Subtype /Image /Width 160 /Height 80 /Length ${data.length} ${filter} >>`,
  data,
});

/** Three pages: turned by 90 degrees, with a crop box and remarks, scanned. It would also like to run a script. */
const plans = pdfOf([
  '<< /Type /Catalog /Pages 2 0 R /OpenAction << /S /JavaScript /JS (app.alert\\(1\\)) >> >>',
  '<< /Type /Pages /Kids [3 0 R 5 0 R 9 0 R] /Count 3 >>',
  '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 400] /Rotate 90 /Contents 4 0 R /Resources << /Font << /F 13 0 R >> >> >>',
  content('0 0 100 100 re f BT /F 48 Tf 200 200 Td (Level 1) Tj ET'),
  '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 400] /CropBox [100 100 500 300] /Contents 6 0 R /Annots [7 0 R 8 0 R] >>',
  content('100 100 50 50 re f'),
  '<< /Type /Annot /Subtype /Square /Rect [300 150 400 250] /IC [1 0 0] /C [1 0 0] /F 4 >>',
  '<< /Type /Annot /Subtype /Link /Rect [100 100 200 200] /A << /S /URI /URI (https://example.org/) >> >>',
  '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 10 0 R /Resources << /XObject << /A 11 0 R /B 12 0 R >> >> >>',
  content('q 400 0 0 200 0 200 cm /A Do Q q 400 0 0 200 0 0 cm /B Do Q'),
  image(
    '/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K -1 /Columns 160 /Rows 80 /BlackIs1 true >>',
    fax,
  ),
  image('/Filter /JPXDecode', jpeg2000),
  '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
]);
const locked = pdfOf(
  [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [] /Count 0 >>',
    `<< /Filter /Standard /V 1 /R 2 /P -4 /O <${'11'.repeat(32)}> /U <${'22'.repeat(32)}> >>`,
  ],
  `/Encrypt 3 0 R /ID [<${'33'.repeat(16)}> <${'33'.repeat(16)}>]`,
);

/** Where the preview is dark or coloured: at the points given in parts of its width and height. */
const inked = (page: Page, points: readonly (readonly [number, number])[]) =>
  page
    .getByTestId('add-dialog')
    .getByRole('img')
    .evaluate(async (img: HTMLImageElement, at) => {
      await img.decode();
      const canvas = document.createElement('canvas');
      canvas.width = img.naturalWidth;
      canvas.height = img.naturalHeight;
      const context = canvas.getContext('2d');
      context?.drawImage(img, 0, 0);
      return at.map(([x, y]) => {
        const pixel = context?.getImageData(Math.floor(x * canvas.width), Math.floor(y * canvas.height), 1, 1).data;
        return (pixel?.[1] ?? 255) < 128;
      });
    }, points);

test('SYN-E-007 a page of a PDF becomes the background of a plan', async () => {
  test.setTimeout(240_000);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  const plan = crypto.randomUUID();
  await admin.publish('An empty plan', [
    {
      ref: { type: 'synoptics.document', id: plan },
      operation: 'create',
      content: {
        schemaVersion: 1,
        id: plan,
        kind: 'plan',
        name: { en: 'Level 1' },
        canvas: { width: 800, height: 500 },
        layers: [{ id: crypto.randomUUID(), name: { en: 'Devices' } }],
        elements: [],
      },
    },
  ]);
  desktop = await openConfiguration(node, adminLogin);
  const { page } = desktop;
  const asked: string[] = [];
  page.on('request', (request) => asked.push(request.url()));
  await newDraft(page, 'From a PDF');
  await openSection(page, 'Plans');
  await page.getByRole('link', { name: 'Level 1' }).click();
  await expect(page.getByTestId('plan-editor')).toHaveAttribute('data-editable', 'true');
  await page.getByRole('button', { name: 'Background…' }).click();
  const dialog = page.getByTestId('add-dialog');
  // The reader is not loaded before a PDF is chosen.
  expect(asked.filter((url) => /pdf/i.test(url))).toEqual([]);
  const choose = (name: string, buffer: Buffer) =>
    dialog.getByLabel(/^File/).setInputFiles({ name, mimeType: 'application/pdf', buffer });

  await choose('locked.pdf', locked);
  await expect(dialog.getByRole('alert')).toContainText('protected with a password');
  await choose('other.pdf', Buffer.from('This is no PDF.'));
  await expect(dialog.getByRole('alert')).toContainText('cannot be read');

  // Turned: what is at the bottom left of the sheet is seen at the top left.
  await choose('level1.pdf', plans);
  await expect(dialog.getByText('5,333 × 8,000 pixels')).toBeVisible();
  await expect(dialog.getByLabel('White ground under the picture')).toBeChecked();
  expect(
    await inked(page, [
      [0.1, 0.05],
      [0.1, 0.95],
      [0.9, 0.05],
      [0.9, 0.95],
    ]),
  ).toEqual([true, false, false, false]);

  // Cut to its crop box; the remark on it is said, not drawn, and the link is nothing.
  await dialog.getByLabel(/^Page/).fill('2');
  await expect(dialog.getByRole('img', { name: 'Page 2' })).toBeVisible();
  await expect(dialog.getByText('1 remark or form field on this page is not shown.')).toBeVisible();
  expect(
    await inked(page, [
      [0.05, 0.9],
      [0.625, 0.5],
      [0.05, 0.1],
    ]),
  ).toEqual([true, false, false]);

  // Scanned: the decoders work under the content policy of the page.
  await dialog.getByLabel(/^Page/).fill('3');
  await expect(dialog.getByRole('img', { name: 'Page 3' })).toBeVisible();
  expect(
    await inked(page, [
      [0.25, 0.25],
      [0.75, 0.25],
      [0.25, 0.75],
      [0.75, 0.75],
    ]),
  ).toEqual([true, false, true, false]);

  // The largest there may be, and one more.
  await dialog.getByLabel(/^Page/).fill('1');
  await dialog.getByLabel(/^Resolution/).fill('1470');
  await expect(dialog.getByRole('alert')).toContainText('too many');
  await expect(dialog.getByRole('button', { name: 'Send' })).toBeDisabled();
  await dialog.getByLabel(/^Resolution/).fill('1469');
  await expect(dialog.getByText('8,161 × 12,242 pixels')).toBeVisible();
  await dialog.getByRole('button', { name: 'Send' }).click();
  await expect(dialog.getByRole('group', { name: 'Size of the plan' })).toBeVisible({ timeout: 150_000 });
  await dialog.getByRole('button', { name: 'Apply' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByTestId('save-status')).toHaveAttribute('data-status', 'saved', { timeout: 20_000 });
  await publishDraft(page, 'From a PDF');
  const { document } = await admin.get<{
    document: { canvas: { width: number; height: number; background: unknown } };
  }>(`/api/v1/synoptics/${plan}`);
  expect(document.canvas).toMatchObject({ width: 8161, height: 12242, background: { kind: 'tiles', ground: 'light' } });
  expect(asked.filter((url) => /(^|\.)example\.org$/.test(new URL(url).hostname))).toEqual([]);
});
