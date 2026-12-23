import { useT } from '@watchpoint/i18n';

/** Says that what is shown was loaded before the last, failed refetch ({@link keptQuery}); same look as the device flags. */
export function StaleNote() {
  const t = useT('app');
  return (
    <p role="status" data-testid="stale-note" className="w-fit rounded bg-wp-surface-raised px-2 py-0.5 text-xs">
      {t('property.stale')}
    </p>
  );
}
