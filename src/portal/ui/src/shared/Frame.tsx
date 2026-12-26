import { useCulture, useT } from '@watchpoint/i18n';
import { type ReactNode, useEffect, useRef } from 'react';
import { NavLink, useLocation } from 'react-router';
import { result } from '../api.ts';
import { Button, Problem, useAction } from './forms.tsx';
import { languages, rememberLanguage } from './language.ts';
import { useApi, useMe, useSessionChanged } from './session.tsx';

export interface Entry {
  to: string;
  label: string;
}

export function LanguageChoice() {
  const t = useT();
  const { culture, setCulture } = useCulture();
  return (
    <select
      aria-label={t('frame.language')}
      value={culture}
      className="rounded-md border border-wp-border bg-wp-surface px-2 py-1 text-wp-text"
      onChange={(event) => {
        rememberLanguage(event.target.value);
        void setCulture(event.target.value);
      }}
    >
      {languages.map((language) => (
        // Each language in itself, so that somebody finds their own.
        <option key={language} value={language} lang={language}>
          {new Intl.DisplayNames([language], { type: 'language' }).of(language)}
        </option>
      ))}
    </select>
  );
}

/** The frame of the pages behind the sign-in. */
export function Frame({ entries, children }: { entries: readonly Entry[]; children: ReactNode }) {
  const t = useT();
  const me = useMe();
  const api = useApi();
  const sessionChanged = useSessionChanged();
  const { busy, error, run } = useAction();
  return (
    <div className="flex min-h-screen flex-col bg-wp-bg text-wp-text">
      <a href="#main" className="sr-only focus:not-sr-only focus:p-2">
        {t('frame.skip')}
      </a>
      <header className="flex flex-wrap items-center gap-x-6 gap-y-2 border-b border-wp-border bg-wp-surface px-4 py-3">
        <span className="font-semibold">{t('frame.name')}</span>
        <nav aria-label={t('frame.menu')} className="flex flex-1 flex-wrap gap-4">
          {entries.map((entry) => (
            <NavLink
              key={entry.to}
              to={entry.to}
              end={entry.to === '/'}
              className={({ isActive }) =>
                isActive ? 'font-semibold underline underline-offset-4' : 'hover:underline'
              }
            >
              {entry.label}
            </NavLink>
          ))}
        </nav>
        <LanguageChoice />
        <bdi>{me.displayName}</bdi>
        <Button
          look="quiet"
          disabled={busy}
          onClick={() =>
            void run(async () => {
              await result(api.client.DELETE('/api/v1/session'));
              await sessionChanged();
            })
          }
        >
          {t('frame.signOut')}
        </Button>
      </header>
      <main id="main" tabIndex={-1} className="mx-auto flex w-full max-w-5xl flex-1 flex-col gap-4 p-4 outline-none">
        {error !== undefined && <Problem error={error} />}
        {children}
      </main>
    </div>
  );
}

/** The frame of the pages before the sign-in. */
export function Card({ title, children }: { title: string; children: ReactNode }) {
  const t = useT();
  return (
    <div className="flex min-h-screen flex-col items-center gap-6 bg-wp-bg p-4 text-wp-text">
      <header className="flex w-full max-w-md items-center justify-between gap-4 pt-8">
        <span className="font-semibold">{t('frame.name')}</span>
        <LanguageChoice />
      </header>
      <main className="flex w-full max-w-md flex-col gap-4 rounded-lg border border-wp-border bg-wp-surface p-6">
        <Title>{title}</Title>
        {children}
      </main>
    </div>
  );
}

/** The heading of a page and the name of its tab. A new page takes the focus here, so that a screen reader says where one is. */
export function Title({ children }: { children: string }) {
  const t = useT();
  const { pathname } = useLocation();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    document.title = `${children} – ${t('frame.name')}`;
  }, [children, t]);
  useEffect(() => {
    heading.current?.focus();
  }, [pathname]);
  return (
    <h1 ref={heading} tabIndex={-1} className="text-xl font-semibold outline-none">
      {children}
    </h1>
  );
}

export function Loading() {
  const t = useT('common');
  return <p role="status">{t('loading')}</p>;
}
