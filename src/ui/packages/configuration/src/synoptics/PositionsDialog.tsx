import { useT } from '@watchpoint/i18n';
import { useId, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { useRegistryApi } from '../registry/queries.ts';
import type { DeviceFilters } from '../registry/registryApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { AddDialog } from './AddDialog.tsx';
import type { PlanDocument } from './document.ts';
import type { Command } from './history.ts';
import { mostLines, placeAt, placedDevices, readPositions } from './placing.ts';

const largest = 5 * 1024 * 1024;
/** So many lines that cannot be used are named, the others counted. */
const named = 50;

/** Reads where devices are from a CSV file, says what that does, and does it as one step. */
export function PositionsDialog(props: {
  document: PlanDocument;
  disabled: boolean;
  symbolSize(): number;
  /** Which devices are looked for: with these filters a native id is told apart from the same one of another server. */
  among: Pick<DeviceFilters, 'location' | 'server'>;
  onApply(command: Command, select: readonly string[]): void;
  onClose(): void;
}) {
  const t = useT('app');
  const registry = useRegistryApi();
  const { document, among } = props;
  const [read, setRead] = useState<ReturnType<typeof readPositions>>();
  const [error, setError] = useState<unknown>();
  const [busy, setBusy] = useState(false);
  const field = useId();
  const open = async (file: File | undefined) => {
    setRead(undefined);
    setError(undefined);
    if (file === undefined) {
      return;
    }
    if (file.size > largest) {
      setError('large');
      return;
    }
    setBusy(true);
    try {
      const text = await file.text();
      if (text.split('\n').length > mostLines + 1) {
        setError('lines');
        return;
      }
      const { devices, more } = await registry.firstDevices(among, mostLines, () => true);
      if (more) {
        // One that was not read would be called unknown.
        setError('devices');
        return;
      }
      setRead(readPositions(text, devices, document.canvas));
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };
  const placed = placedDevices(document);
  const positions = read?.found ?? [];
  const done = placeAt(document, positions, props.symbolSize(), () => crypto.randomUUID());
  const known = positions.filter((p) => placed.has(p.device)).length;
  const problems = read?.problems ?? [];
  return (
    <AddDialog
      title={t('config.synoptics.positions.title')}
      confirm={t('config.synoptics.apply')}
      ready={done.ids.length > 0}
      disabled={props.disabled}
      onClose={props.onClose}
      onSubmit={() => {
        props.onApply(done.command, done.ids);
      }}
    >
      <p>{t('config.synoptics.positions.help')}</p>
      <label htmlFor={field}>{t('config.synoptics.positions.file')}</label>
      <input
        id={field}
        type="file"
        accept=".csv,text/csv"
        className={fieldClass}
        disabled={busy}
        onChange={(event) => {
          void open(event.target.files?.[0]);
        }}
      />
      {error === undefined ? null : typeof error === 'string' ? (
        <p role="alert">{t(`config.synoptics.positions.${error}`, { count: mostLines })}</p>
      ) : (
        <PageError error={error} />
      )}
      {read === undefined ? null : (
        <>
          <p role="status" data-testid="positions-found">
            {t('config.synoptics.positions.found', {
              moved: known - done.left.length,
              added: positions.length - known,
            })}
            {done.left.length === 0 ? '' : ` ${t('config.synoptics.positions.left', { count: done.left.length })}`}
          </p>
          {problems.length === 0 ? null : (
            <section aria-label={t('config.synoptics.positions.problems', { count: problems.length })}>
              <h3 className="font-medium">{t('config.synoptics.positions.problems', { count: problems.length })}</h3>
              <ul className="max-h-40 overflow-auto">
                {problems.slice(0, named).map(({ line, id, reason }) => (
                  <li key={line}>{t(`config.synoptics.positions.reason.${reason}`, { line, id: id.slice(0, 80) })}</li>
                ))}
              </ul>
            </section>
          )}
        </>
      )}
    </AddDialog>
  );
}
