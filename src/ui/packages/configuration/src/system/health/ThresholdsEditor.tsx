import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useErrorText, useOperation } from '@watchpoint/operation';
import { Button, Dialog, Field, Message, Table, TextInput } from '@watchpoint/ui';
import { useMemo, useState } from 'react';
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
        <Message tone="error">{errorText(thresholds.error).title}</Message>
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
        <Message tone="error" testId="health-thresholds-error" title={problems.title}>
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
        </Message>
      )}
      <Table>
        <thead>
          <tr>
            <th scope="col">{t('health.ui.metric')}</th>
            <th scope="col">{t('health.ui.warningAt')}</th>
            <th scope="col">{t('health.ui.errorAt')}</th>
            <th scope="col">{t('health.ui.thresholds.sustain')}</th>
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
                    <td key={field}>
                      <TextInput
                        type="number"
                        step={field === 'sustainSeconds' ? 1 : 'any'}
                        min={0}
                        required={field === 'sustainSeconds'}
                        aria-label={shown === undefined ? label : `${label} (${shown})`}
                        value={row[field]}
                        onChange={(event) => set({ ...row, [field]: event.target.value })}
                        size="sm"
                        className="w-32!"
                        {...(shown === undefined
                          ? {}
                          : {
                              after: (
                                <span data-testid="health-unit" aria-hidden="true">
                                  {shown}
                                </span>
                              ),
                            })}
                      />
                    </td>
                  );
                })}
                <td>
                  <Button
                    size="sm"
                    disabled={same(row, toRow(rule))}
                    aria-label={t('health.ui.thresholds.resetMetric', { metric: name })}
                    onClick={() => set(toRow(rule))}
                  >
                    {t('health.ui.thresholds.reset')}
                  </Button>
                </td>
              </tr>
            );
          })}
        </tbody>
      </Table>
      <div className="flex justify-end gap-2">
        <Button onClick={props.onClose}>{t('health.ui.thresholds.cancel')}</Button>
        <Button type="submit" variant="primary" disabled={saving}>
          {t('health.ui.thresholds.save')}
        </Button>
      </div>
    </form>
  );
}
