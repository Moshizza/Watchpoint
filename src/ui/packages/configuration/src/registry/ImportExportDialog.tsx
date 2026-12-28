import { useCulture, useT } from '@watchpoint/i18n';
import { useEffect, useRef, useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import type { ObjectRef } from '../shared/configApi.ts';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { useRegistryApi } from './queries.ts';
import type { BundleImport, BundleSource, TableFormat, TableImport } from './registryApi.ts';
import { registryTypes } from './registryTypes.ts';

/** Columns of the CFG tabular mapping of each registry type (`ModuleObjectTypes.Registry`), by JSON pointer. */
export const tableColumns: Record<string, string[]> = {
  [registryTypes.device]: [
    '/name/default',
    '/type',
    '/serverId',
    '/locationId',
    '/parentId',
    '/tags',
    '/enabled',
    '/maintenance',
  ],
  [registryTypes.location]: ['/name/default', '/parentId', '/kind', '/timeZone'],
  [registryTypes.tag]: ['/key', '/name/default', '/familyId', '/color'],
};

/** Translation key of a table column. */
export const columnKey = (field: string) => `config.registry.tableColumns.${field.slice(1).replaceAll('/', '.')}`;

/** Hands a file to the browser as a download. */
export function saveFile(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  link.click();
  URL.revokeObjectURL(url);
}

/** How often the first line has a sign outside quotes. */
function inFirstLine(text: string, sign: string): number {
  let [count, quoted] = [0, false];
  for (const c of text) {
    if (c === '"') {
      quoted = !quoted;
    } else if (!quoted && (c === '\n' || c === '\r')) {
      break;
    } else if (!quoted && c === sign) {
      count += 1;
    }
  }
  return count;
}
export const hasSemicolons = (text: string) => inFirstLine(text, ';') > 0;

/** What parts the cells of a file, one sign for all of it: as the server finds it (CFG `TableFiles`). */
const separatorOf = (text: string) => (inFirstLine(text, ';') > inFirstLine(text, ',') ? ';' : ',');

/** RFC 4180 CSV (quoted fields, doubled quotes, CRLF or LF) for the import preview. */
export function parseCsv(text: string, separator: ',' | ';' = separatorOf(text)): string[][] {
  const rows: string[][] = [];
  let row: string[] = [];
  let field = '';
  let quoted = false;
  const source = text.startsWith('\uFEFF') ? text.slice(1) : text;
  for (let i = 0; i < source.length; i += 1) {
    const c = source[i];
    if (quoted) {
      if (c === '"' && source[i + 1] === '"') {
        field += '"';
        i += 1;
      } else if (c === '"') {
        quoted = false;
      } else {
        field += c;
      }
    } else if (c === '"') {
      quoted = true;
    } else if (c === separator) {
      row.push(field);
      field = '';
    } else if (c === '\n' || c === '\r') {
      if (c === '\r' && source[i + 1] === '\n') {
        i += 1;
      }
      row.push(field);
      rows.push(row);
      row = [];
      field = '';
    } else {
      field += c;
    }
  }
  if (field !== '' || row.length > 0) {
    row.push(field);
    rows.push(row);
  }
  return rows;
}

/** Only the chosen columns of an exported CSV (the id column and the key row stay: the file re-imports). */
export function keepColumns(rows: string[][], fields: readonly string[]): string[][] {
  const keys = rows[1] ?? [];
  const kept = keys.map((key, index) => (index === 0 || fields.includes(key) ? index : -1)).filter((i) => i >= 0);
  return rows.map((row) => kept.map((index) => row[index] ?? ''));
}

const csvText = (rows: string[][]) =>
  rows
    .map((row) => row.map((cell) => (/[",;\n\r]/.test(cell) ? `"${cell.replaceAll('"', '""')}"` : cell)).join(','))
    .join('\r\n');

const formatOf = (file: File): TableFormat => (file.name.toLowerCase().endsWith('.xlsx') ? 'xlsx' : 'csv');

/** A bundle with files is a ZIP, whatever its name says. */
const isZip = async (file: File) => (await file.slice(0, 2).text()) === 'PK';

type Mode = 'export' | 'import' | 'bundle';

/**
 * Import/export of a registry type (UIF §8): CSV/XLSX export with a column chooser; import = file → server-side parse
 * (dry run) → preview with per-row problems → apply (the server writes a new draft, which becomes the active one);
 * bundle export/import of the selected objects (CFG §10.1): JSON, or a ZIP when they use files.
 */
export function ImportExportDialog(props: { type: string; selection: readonly ObjectRef[]; onClose(): void }) {
  const t = useT('app');
  const codeText = useCodeText();
  const { culture } = useCulture();
  const registry = useRegistryApi();
  const { select, notify } = useDrafts();
  const columns = tableColumns[props.type] ?? [];
  const [mode, setMode] = useState<Mode>('export');
  const [format, setFormat] = useState<TableFormat>('csv');
  const [chosen, setChosen] = useState<string[]>(columns);
  const [file, setFile] = useState<File | undefined>(undefined);
  const [preview, setPreview] = useState<{ check: TableImport; rows: string[][] } | undefined>(undefined);
  const [bundle, setBundle] = useState<{ source: BundleSource; report: BundleImport } | undefined>(undefined);
  const [sent, setSent] = useState<number | undefined>(undefined);
  const [dependencies, setDependencies] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);

  // Closing the dialog stops what is being sent.
  const open = useRef<AbortController>(undefined);
  useEffect(() => {
    const controller = new AbortController();
    open.current = controller;
    return () => {
      controller.abort();
    };
  }, []);

  const act = async (work: () => Promise<void>) => {
    setBusy(true);
    setError(undefined);
    try {
      await work();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  const exportTable = () =>
    act(async () => {
      const answer = await registry.exportTable(props.type, format, culture);
      const name = answer.fileName ?? `${props.type}.${format}`;
      if (format === 'csv' && chosen.length < columns.length) {
        const kept = keepColumns(parseCsv(await answer.blob.text()), chosen);
        saveFile(new Blob([csvText(kept)], { type: 'text/csv' }), name);
      } else {
        saveFile(answer.blob, name);
      }
    });

  const checkTable = (picked: File) =>
    act(async () => {
      setPreview(undefined);
      const check = await registry.importTable(props.type, formatOf(picked), picked, true);
      const rows = formatOf(picked) === 'csv' ? parseCsv(await picked.text()).slice(2, 102) : [];
      setPreview({ check, rows });
    });

  const applied = (draft: string | null) => {
    if (draft !== null) {
      select(draft);
      notify({ key: 'config.registry.importExport.applied', tone: 'info' });
    }
    props.onClose();
  };

  const applyTable = () =>
    act(async () => {
      if (file !== undefined) {
        applied((await registry.importTable(props.type, formatOf(file), file, false)).draft);
      }
    });

  const exportBundle = () =>
    act(async () => {
      const answer = await registry.exportBundle([...props.selection], dependencies);
      saveFile(answer.blob, answer.fileName ?? 'watchpoint-config.json');
    });

  const checkBundle = (picked: File) =>
    act(async () => {
      setBundle(undefined);
      const signal = open.current?.signal ?? AbortSignal.abort();
      try {
        const source = (await isZip(picked))
          ? await registry.uploadBundle(picked, setSent, signal)
          : { bundle: JSON.parse(await picked.text()) as unknown };
        if (signal.aborted) {
          return;
        }
        setBundle({ source, report: await registry.importBundle(source, true) });
      } finally {
        setSent(undefined);
      }
    });

  const applyBundle = () =>
    act(async () => {
      if (bundle !== undefined) {
        applied((await registry.importBundle(bundle.source, false)).draft);
      }
    });

  const problemsByRow = new Map<number, string[]>();
  for (const { row, problem } of preview?.check.problems ?? []) {
    problemsByRow.set(row, [...(problemsByRow.get(row) ?? []), codeText(problem.code, problem.args)]);
  }
  const blocking = (preview?.check.problems ?? []).some(({ problem }) => problem.severity === 'error');

  return (
    <Dialog title={t('config.registry.importExport.title')} onClose={props.onClose} testId="import-export" wide>
      <div role="radiogroup" aria-label={t('config.registry.importExport.mode')} className="flex gap-3 text-sm">
        {(['export', 'import', 'bundle'] as const).map((value) => (
          <label key={value} className="flex items-center gap-1">
            <input
              type="radio"
              name="import-export-mode"
              checked={mode === value}
              onChange={() => {
                setMode(value);
              }}
            />
            {t(`config.registry.importExport.modes.${value}`)}
          </label>
        ))}
      </div>
      {error === undefined ? null : <PageError error={error} />}
      {mode === 'export' ? (
        <div className="flex flex-col gap-2">
          <div role="radiogroup" aria-label={t('config.registry.importExport.format')} className="flex gap-3 text-sm">
            {(['csv', 'xlsx'] as const).map((value) => (
              <label key={value} className="flex items-center gap-1">
                <input
                  type="radio"
                  name="export-format"
                  checked={format === value}
                  onChange={() => {
                    setFormat(value);
                  }}
                />
                {t(`config.registry.importExport.formats.${value}`)}
              </label>
            ))}
          </div>
          <fieldset className="flex flex-col gap-1 text-sm" disabled={format === 'xlsx'}>
            <legend>{t('config.registry.importExport.columns')}</legend>
            {columns.map((field) => (
              <label key={field} className="flex items-center gap-1">
                <input
                  type="checkbox"
                  checked={chosen.includes(field)}
                  onChange={(event) => {
                    setChosen(event.target.checked ? [...chosen, field] : chosen.filter((c) => c !== field));
                  }}
                />
                {t(columnKey(field))}
              </label>
            ))}
            {format === 'xlsx' ? (
              <p className="text-wp-text-muted">{t('config.registry.importExport.allColumns')}</p>
            ) : null}
          </fieldset>
          <button type="button" className={primaryButtonClass} disabled={busy} onClick={() => void exportTable()}>
            {t('config.registry.importExport.export')}
          </button>
        </div>
      ) : null}
      {mode === 'import' ? (
        <div className="flex flex-col gap-2">
          <label className="flex items-center gap-2 text-sm">
            {t('config.registry.importExport.file')}
            <input
              type="file"
              accept=".csv,.xlsx"
              onChange={(event) => {
                const picked = event.target.files?.[0];
                setFile(picked);
                if (picked !== undefined) {
                  void checkTable(picked);
                }
              }}
            />
          </label>
          {preview === undefined ? null : (
            <>
              <p data-testid="import-summary" className="text-sm">
                {t('config.registry.importExport.summary', {
                  rows: preview.check.rows,
                  creates: preview.check.creates,
                  updates: preview.check.updates,
                  problems: preview.check.problems.length,
                })}
              </p>
              <table className="text-sm" data-testid="import-preview">
                <thead>
                  <tr>
                    <th scope="col">{t('config.registry.importExport.row')}</th>
                    <th scope="col">{t('config.registry.importExport.values')}</th>
                    <th scope="col">{t('config.registry.importExport.problems')}</th>
                  </tr>
                </thead>
                <tbody>
                  {(preview.rows.length > 0
                    ? preview.rows.map((cells, index) => ({ row: index + 3, cells }))
                    : [...problemsByRow.keys()].map((row) => ({ row, cells: [] as string[] }))
                  ).map(({ row, cells }) => (
                    <tr
                      key={row}
                      data-testid={`import-row-${row}`}
                      data-problem={problemsByRow.has(row) ? 'true' : undefined}
                    >
                      <td>{row}</td>
                      <td>{cells.join(' · ')}</td>
                      <td>{(problemsByRow.get(row) ?? []).join('; ')}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
              <button
                type="button"
                className={primaryButtonClass}
                disabled={busy || blocking}
                onClick={() => void applyTable()}
              >
                {t('config.registry.importExport.apply')}
              </button>
            </>
          )}
        </div>
      ) : null}
      {mode === 'bundle' ? (
        <div className="flex flex-col gap-2">
          <label className="flex items-center gap-1 text-sm">
            <input
              type="checkbox"
              checked={dependencies}
              onChange={(event) => {
                setDependencies(event.target.checked);
              }}
            />
            {t('config.registry.importExport.dependencies')}
          </label>
          <button
            type="button"
            className={buttonClass}
            disabled={busy || props.selection.length === 0}
            onClick={() => void exportBundle()}
          >
            {t('config.registry.importExport.exportBundle', { count: props.selection.length })}
          </button>
          <label className="flex items-center gap-2 text-sm">
            {t('config.registry.importExport.bundleFile')}
            <input
              type="file"
              accept=".json,.zip,application/json,application/zip"
              disabled={busy}
              onChange={(event) => {
                const picked = event.target.files?.[0];
                if (picked !== undefined) {
                  void checkBundle(picked);
                }
              }}
            />
          </label>
          {sent === undefined ? null : (
            <p role="status" className="text-sm">
              {t('config.registry.importExport.sending', { part: sent })}
            </p>
          )}
          {bundle === undefined ? null : (
            <>
              <p data-testid="bundle-summary" className="text-sm">
                {t('config.registry.importExport.bundleSummary', {
                  creates: bundle.report.creates,
                  updates: bundle.report.updates,
                  unchanged: bundle.report.unchanged,
                  conflicts: bundle.report.conflicts,
                })}
              </p>
              {(bundle.report.files ?? 0) === 0 ? null : (
                <p className="text-sm">
                  {t('config.registry.importExport.bundleFiles', { count: bundle.report.files })}
                </p>
              )}
              <ul className="text-sm">
                {bundle.report.unmappedReferences.map((problem, index) => (
                  <li key={index}>{codeText(problem.code, problem.args)}</li>
                ))}
              </ul>
              <button type="button" className={primaryButtonClass} disabled={busy} onClick={() => void applyBundle()}>
                {t('config.registry.importExport.apply')}
              </button>
            </>
          )}
        </div>
      ) : null}
    </Dialog>
  );
}
