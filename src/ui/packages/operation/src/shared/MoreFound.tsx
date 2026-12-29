import { useT } from '@watchpoint/i18n';

/** Under a list of matches that stops before the last one: what is not in it is found by writing more. */
export function MoreFound(props: { more: boolean }) {
  const t = useT('app');
  return props.more ? (
    <p role="status" className="px-2 py-1 text-xs text-wp-text-muted">
      {t('search.more')}
    </p>
  ) : null;
}
