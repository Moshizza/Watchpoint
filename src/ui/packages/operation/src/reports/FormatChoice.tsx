import { useFormats } from './hooks.ts';
import type { ReportFormat } from './model.ts';
import { useReportText } from './text.ts';

/** The formats to make; one that this server cannot make says why. */
export function FormatChoice(props: { value: readonly ReportFormat[]; onChange: (value: ReportFormat[]) => void }) {
  const { t } = useReportText();
  const formats = useFormats().data?.items ?? [];
  return (
    <fieldset className="flex flex-wrap items-center gap-4" data-testid="report-formats">
      <legend className="text-xs">{t('reportPages.formats')}</legend>
      {formats.map(({ format, available, reason }) => {
        const chosen = props.value.includes(format);
        return (
          <label key={format} className="flex items-center gap-1 text-sm">
            <input
              type="checkbox"
              checked={chosen}
              disabled={!available && !chosen}
              onChange={() =>
                props.onChange(chosen ? props.value.filter((f) => f !== format) : [...props.value, format])
              }
            />
            {t(`reportPages.format.${format}`)}
            {available ? null : (
              <span className="text-xs text-wp-text-muted">
                {t('errors:reports.pdf.unavailable', { reason: reason ?? 'other' })}
              </span>
            )}
          </label>
        );
      })}
    </fieldset>
  );
}
