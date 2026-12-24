import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useErrorText, useOperation } from '@watchpoint/operation';
import { useMemo, useState } from 'react';
import { Dialog, buttonClass, primaryButtonClass } from '../../shared/Dialog.tsx';
import { healthApi, type ThresholdRule, type Thresholds } from './healthApi.ts';

const queryKey = ['health', 'thresholds'] as const;

const fields = ['warning', 'error', 'sustainSeconds'] as const;
type Field = (typeof fields)[number];
type Row = Record<Field, string>;

const toRow = (rule: ThresholdRule): Row => ({
  warning: rule.warning?.toString() ?? '',
  error: rule.error?.toString() ?? '',
  sustainSeconds: rule.sustainSeconds.toString(),
});

const same = (a: Row, b: Row) => fields.every((field) => a[field] === b[field]);

// The message key of a unit's short name (`health.units.*`).
const unitKeys: Record<string, string> = {
  '%': 'percent',
  GB: 'gigabytes',
  s: 'seconds',
  ms: 'milliseconds',
  records: 'records',
  days: 'days',
  h: 'hours',
};

const toNumber = (text: string) => (text.trim() === '' ? null : Number(text));

/** The site's thresholds (HLT §5): a row that differs from the default is saved as an override. */
export function ThresholdsEditor(props: { onClose: () => void }) {
  const t = useT('app');
  const errorText = useErrorText();
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const thresholds = useQuery({ queryKey, queryFn: health.thresholds, gcTime: 0, staleTime: Infinity });
  return (
    <Dialog title={t('health.ui.thresholds.title')} onClose={props.onClose} testId="health-thresholds" wide>
      {thresholds.error !== null ? (
        <p role="alert">{errorText(thresholds.error).title}</p>
      ) : thresholds.data === undefined ? null : (
        <ThresholdsForm document={thresholds.data} onClose={props.onClose} />
      )}
    </Dialog>
  );
}

function ThresholdsForm(props: { document: Thresholds; onClose: () => void }) {
  const t = useT('app');
  const errorText = useErrorText();
  const queryClient = useQueryClient();
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const { defaults, rules, etag } = props.document;
  const [rows, setRows] = useState<Record<string, Row>>(() =>
    Object.fromEntries(
      defaults.map((rule) => [rule.metric, toRow(rules.find((own) => own.metric === rule.metric) ?? rule)]),
    ),
  );
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState<unknown>();
  const changed = defaults.filter((rule) => !same(rows[rule.metric] ?? toRow(rule), toRow(rule)));
  const problems = failure === undefined ? undefined : errorText(failure);

  const save = async () => {
    setSaving(true);
    setFailure(undefined);
    try {
      await health.saveThresholds(
        changed.map((rule) => {
          const row = rows[rule.metric] ?? toRow(rule);
          return {
            metric: rule.metric,
            direction: rule.direction,
            warning: toNumber(row.warning),
            error: toNumber(row.error),
            sustainSeconds: Math.round(Number(row.sustainSeconds)),
          };
        }),
        etag,
      );
      queryClient.removeQueries({ queryKey });
      props.onClose();
    } catch (error) {
      setFailure(error);
    } finally {
      setSaving(false);
    }
  };

  // The server points at the rules as they were sent.
  const problemMetric = (path: string) => changed[Number(/^\/rules\/(\d+)/.exec(path)?.[1] ?? -1)]?.metric;

  return (
    <form
      className="flex flex-col gap-3"
      onSubmit={(event) => {
        event.preventDefault();
        void save();
      }}
    >
      <p className="text-sm text-wp-text-muted">{t('health.ui.thresholds.hint')}</p>
      {problems === undefined ? null : (
        <div role="alert" data-testid="health-thresholds-error" className="text-sm text-wp-state-fault-fg">
          <p>{problems.title}</p>
          <ul>
            {problems.fields.map((field) => {
              const metric = problemMetric(field.path);
              return (
                <li key={`${field.path}-${field.message}`}>
                  {metric === undefined ? null : `${t(`health.metrics.${metric}`)}: `}
                  {field.message}
                </li>
              );
            })}
          </ul>
        </div>
      )}
      <table className="w-full text-sm">
        <thead>
          <tr>
            <th scope="col" className="text-start">
              {t('health.ui.metric')}
            </th>
            <th scope="col" className="text-start">
              {t('health.ui.warningAt')}
            </th>
            <th scope="col" className="text-start">
              {t('health.ui.errorAt')}
            </th>
            <th scope="col" className="text-start">
              {t('health.ui.thresholds.sustain')}
            </th>
            <th scope="col">
              <span className="sr-only">{t('health.ui.thresholds.reset')}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {defaults.map((rule) => {
            const name = t(`health.metrics.${rule.metric}`);
            const row = rows[rule.metric] ?? toRow(rule);
            const unitKey = unitKeys[rule.unit ?? ''];
            const unit = unitKey === undefined ? undefined : t(`health.units.${unitKey}`);
            const set = (next: Row) => setRows((current) => ({ ...current, [rule.metric]: next }));
            return (
              <tr key={rule.metric} data-metric={rule.metric}>
                <th scope="row" className="pe-3 text-start font-normal">
                  {name}
                </th>
                {fields.map((field) => {
                  const header = t(
                    field === 'sustainSeconds'
                      ? 'health.ui.thresholds.sustain'
                      : field === 'warning'
                        ? 'health.ui.warningAt'
                        : 'health.ui.errorAt',
                  );
                  // The duration names its unit in the column header.
                  const shown = field === 'sustainSeconds' ? undefined : unit;
                  const label = t('health.ui.thresholds.field', { metric: name, field: header });
                  return (
                    <td key={field} className="pe-2 py-0.5">
                      <input
                        type="number"
                        step={field === 'sustainSeconds' ? 1 : 'any'}
                        min={0}
                        required={field === 'sustainSeconds'}
                        aria-label={shown === undefined ? label : `${label} (${shown})`}
                        value={row[field]}
                        onChange={(event) => set({ ...row, [field]: event.target.value })}
                        className="w-28 rounded border border-wp-border bg-wp-surface px-2 py-0.5"
                      />
                      {shown === undefined ? null : (
                        <span data-testid="health-unit" aria-hidden="true" className="ps-1 text-wp-text-muted">
                          {shown}
                        </span>
                      )}
                    </td>
                  );
                })}
                <td>
                  <button
                    type="button"
                    className={buttonClass}
                    disabled={same(row, toRow(rule))}
                    aria-label={t('health.ui.thresholds.resetMetric', { metric: name })}
                    onClick={() => set(toRow(rule))}
                  >
                    {t('health.ui.thresholds.reset')}
                  </button>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
      <div className="flex justify-end gap-2">
        <button type="button" className={buttonClass} onClick={props.onClose}>
          {t('health.ui.thresholds.cancel')}
        </button>
        <button type="submit" className={primaryButtonClass} disabled={saving}>
          {t('health.ui.thresholds.save')}
        </button>
      </div>
    </form>
  );
}
