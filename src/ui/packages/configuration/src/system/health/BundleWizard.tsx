import { useMutation, useQuery } from '@tanstack/react-query';
import { formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { Button, Checkbox, Dialog, Field, Message, Table, TextInput } from '@watchpoint/ui';
import { useId, useMemo, useState } from 'react';
import { PageError } from '../../shared/ConfigPage.tsx';
import { bundleParts, healthApi, type BundlePart, type BundlePreview } from './healthApi.ts';

/** `yyyy-MM-ddTHH:mm` of a date, for `datetime-local` inputs (local time). */
const localInput = (date: Date) => {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${String(date.getFullYear())}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
};

/** Bytes as B, KB, MB or GB. */
function useSize() {
  const { culture } = useCulture();
  return (bytes: number) => {
    const units = ['B', 'KB', 'MB', 'GB'] as const;
    let value = bytes;
    let unit = 0;
    while (value >= 1024 && unit < units.length - 1) {
      value /= 1024;
      unit += 1;
    }
    return formatNumber(value, { culture, decimals: unit === 0 ? 0 : 1, unit: units[unit] ?? 'B' });
  };
}

/**
 * The diagnostic bundle wizard (HLT §8): choose the parts and the range, see the list of files first, then build after
 * confirming (a job), and download once it is ready.
 */
export function BundleWizard(props: { onClose: () => void }) {
  const t = useT('app');
  const size = useSize();
  const { api } = useOperation();
  const health = useMemo(() => healthApi(api), [api]);
  const formId = useId();
  const [include, setInclude] = useState<BundlePart[]>([...bundleParts]);
  const [from, setFrom] = useState(() => localInput(new Date(Date.now() - 24 * 3_600_000)));
  const [to, setTo] = useState(() => localInput(new Date()));
  const [redactIps, setRedactIps] = useState(false);

  const preview = useMutation({
    mutationFn: () =>
      health.preview({ include, from: new Date(from).toISOString(), to: new Date(to).toISOString(), redactIps }),
  });
  const confirm = useMutation({ mutationFn: (id: string) => health.confirm(id) });
  const jobId = confirm.data?.jobId;
  const job = useQuery({
    queryKey: ['health', 'bundle-job', jobId],
    queryFn: () => health.job(jobId ?? ''),
    enabled: jobId !== undefined,
    refetchInterval: (query) =>
      query.state.data === undefined || query.state.data.status === 'running' ? 1000 : false,
  });
  const status = job.data ?? confirm.data;
  const built = status?.status === 'succeeded' ? status.result : undefined;

  const download = async (id: string) => {
    const file = await health.download(id);
    const url = URL.createObjectURL(file.blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = file.fileName ?? `watchpoint-diagnostics-${id}.zip`;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 60_000);
  };

  const toggle = (part: BundlePart, on: boolean) =>
    setInclude((current) =>
      on ? bundleParts.filter((p) => p === part || current.includes(p)) : current.filter((p) => p !== part),
    );

  const footer =
    preview.data === undefined ? (
      <Button type="submit" form={formId} variant="primary" disabled={include.length === 0 || preview.isPending}>
        {t('health.ui.bundle.preview')}
      </Button>
    ) : status === undefined ? (
      <Button variant="primary" disabled={confirm.isPending} onClick={() => confirm.mutate(preview.data.id)}>
        {t('health.ui.bundle.confirm')}
      </Button>
    ) : built === undefined || built === null ? null : (
      <Button variant="primary" onClick={() => void download(built.id)}>
        {t('health.ui.bundle.download')}
      </Button>
    );

  return (
    <Dialog title={t('health.ui.bundle.title')} onClose={props.onClose} testId="health-bundle" footer={footer} wide>
      {preview.data === undefined ? (
        <form
          id={formId}
          className="flex flex-col gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            preview.mutate();
          }}
        >
          <fieldset className="flex flex-col gap-1">
            <legend className="font-semibold">{t('health.ui.bundle.parts')}</legend>
            {bundleParts.map((part) => (
              <Checkbox
                key={part}
                checked={include.includes(part)}
                onChange={(event) => toggle(part, event.target.checked)}
              >
                {t(`health.ui.bundle.part.${part}`)}
              </Checkbox>
            ))}
          </fieldset>
          <div className="flex flex-wrap gap-3">
            <Field label={t('health.ui.bundle.from')}>
              <TextInput
                type="datetime-local"
                value={from}
                onChange={(event) => setFrom(event.target.value)}
                size="sm"
              />
            </Field>
            <Field label={t('health.ui.bundle.to')}>
              <TextInput type="datetime-local" value={to} onChange={(event) => setTo(event.target.value)} size="sm" />
            </Field>
          </div>
          <Checkbox checked={redactIps} onChange={(event) => setRedactIps(event.target.checked)}>
            {t('health.ui.bundle.redactIps')}
          </Checkbox>
          <p className="text-xs text-wp-text-muted">{t('health.ui.bundle.redaction')}</p>
          {preview.error === null ? null : <PageError error={preview.error} />}
        </form>
      ) : (
        <PreviewList preview={preview.data} size={size} />
      )}
      {confirm.error === null ? null : <PageError error={confirm.error} />}
      {status === undefined ? null : status.status === 'running' ? (
        <p role="status">{t('health.ui.bundle.building', { progress: status.progress })}</p>
      ) : status.status === 'succeeded' ? (
        <p role="status" data-testid="health-bundle-ready">
          {t('health.ui.bundle.ready')}
        </p>
      ) : (
        <Message tone="error">{t('health.ui.bundle.failed')}</Message>
      )}
    </Dialog>
  );
}

function PreviewList(props: { preview: BundlePreview; size: (bytes: number) => string }) {
  const t = useT('app');
  return (
    <Table data-testid="health-bundle-preview">
      <caption className="text-start font-semibold">{t('health.ui.bundle.files')}</caption>
      <thead>
        <tr>
          <th scope="col">{t('health.ui.bundle.path')}</th>
          <th scope="col" className="text-end">
            {t('health.ui.bundle.size')}
          </th>
        </tr>
      </thead>
      <tbody>
        {props.preview.entries.map((entry) => (
          <tr key={entry.path}>
            <td>
              <bdi>{entry.path}</bdi>
            </td>
            <td className="text-end">{props.size(entry.bytes)}</td>
          </tr>
        ))}
      </tbody>
      <tfoot>
        <tr>
          <td colSpan={2} className="text-end font-semibold">
            {t('health.ui.bundle.total', { size: props.size(props.preview.totalBytes) })}
          </td>
        </tr>
      </tfoot>
    </Table>
  );
}
