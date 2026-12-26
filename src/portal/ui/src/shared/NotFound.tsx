import { useT } from '@watchpoint/i18n';
import { Link } from 'react-router';
import { Title } from './Frame.tsx';

export function NotFound() {
  const t = useT();
  return (
    <>
      <Title>{t('notFound.title')}</Title>
      <Link to="/" className="underline">
        {t('notFound.back')}
      </Link>
    </>
  );
}
