import { useT } from '@watchpoint/i18n';

/**
 * Says that what is shown may not be current: the live connection is lost, or it was loaded before the last, failed
 * refetch ({@link keptQuery}). Same look as the device flags.
 */
export function StaleNote() {
  const t = useT('app');
  return (
    <p role="status" data-testid="stale-note" className="w-fit rounded bg-wp-surface-raised px-2 py-0.5 text-xs">
      {t('property.stale')}
    </p>
  );
}
