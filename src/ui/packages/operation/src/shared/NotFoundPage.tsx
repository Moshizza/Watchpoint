import { useT } from '@watchpoint/i18n';
import { TabLink } from '../shell/TabLink.tsx';

/** Shown for unknown routes and unknown entities. */
export function NotFoundPage(props: { title?: string }) {
  const t = useT('app');
  return (
    <section role="alert" className="flex flex-col items-start gap-2 p-4" data-testid="not-found">
      <h1 className="text-lg font-semibold">{props.title ?? t('notFound.title')}</h1>
      <TabLink to="/explore" className="text-wp-accent hover:underline">
        {t('notFound.back')}
      </TabLink>
    </section>
  );
}
