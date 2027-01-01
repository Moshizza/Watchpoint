import { Checkbox } from '@watchpoint/ui';
import { useFormats } from './hooks.ts';
import type { ReportFormat } from './model.ts';
import { useReportText } from './text.ts';

/** The formats to make; one that this server cannot make says why. */
export function FormatChoice(props: { value: readonly ReportFormat[]; onChange: (value: ReportFormat[]) => void }) {
  const { t } = useReportText();
  const formats = useFormats().data?.items ?? [];
  return (
    <fieldset className="flex flex-wrap items-start gap-x-5" data-testid="report-formats">
      <legend className="text-sm font-semibold">{t('reportPages.formats')}</legend>
      {formats.map(({ format, available, reason }) => {
        const chosen = props.value.includes(format);
        return (
          <Checkbox
            key={format}
            checked={chosen}
            disabled={!available && !chosen}
            onChange={() => props.onChange(chosen ? props.value.filter((f) => f !== format) : [...props.value, format])}
          >
            {t(`reportPages.format.${format}`)}
            {available ? null : (
              <span className="text-wp-text-muted">
                {' '}
                {t('errors:reports.pdf.unavailable', { reason: reason ?? 'other' })}
              </span>
            )}
          </Checkbox>
        );
      })}
    </fieldset>
  );
}
