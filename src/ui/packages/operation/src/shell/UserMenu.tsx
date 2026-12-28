import { useCulture, useT } from '@watchpoint/i18n';
import { applyTheme, type ThemeName } from '@watchpoint/ui';
import { User } from 'lucide-react';
import { useEffect, useState } from 'react';
import { useNavigate } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { useSession } from '../auth/useSession.ts';
import { usePreferences } from '../shared/preferences.ts';
import { useSiteInfo } from '../shared/queries.ts';

const cultures = ['en', 'fr', 'ar'] as const;
const themes: ThemeName[] = ['dark', 'light', 'high-contrast'];
const userLabel = (user: { readonly [key: string]: unknown } | undefined): string =>
  typeof user?.['displayName'] === 'string'
    ? user['displayName']
    : typeof user?.['login'] === 'string'
      ? user['login']
      : '';
export type TimeDisplay = 'user' | 'site';

/** User menu: language, theme, time display, about, sign out (spec UIO §4.2). */
export function UserMenu() {
  const t = useT('app');
  const { culture, setCulture } = useCulture();
  const { auth } = useOperation();
  const navigate = useNavigate();
  const session = useSession();
  const prefs = usePreferences();
  const site = useSiteInfo();
  const [open, setOpen] = useState(false);
  const [theme, setTheme] = useState<ThemeName>(() => prefs.read<ThemeName>('theme', 'dark'));
  const [timeDisplay, setTimeDisplay] = useState<TimeDisplay>(() => prefs.read<TimeDisplay>('timeDisplay', 'user'));

  useEffect(() => {
    applyTheme(theme);
  }, [theme]);
  const chooseTheme = (next: ThemeName) => {
    setTheme(next);
    applyTheme(next);
    prefs.write('theme', next);
  };
  const signOut = async () => {
    await auth.signOut();
    void navigate('/sign-in', { replace: true });
  };
  const select = 'rounded-md border border-wp-border bg-wp-bg px-2 py-1 text-sm';

  return (
    <div className="relative">
      <button
        type="button"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={t('userMenu.label')}
        className="flex items-center gap-2 rounded-md px-2 py-1 hover:bg-wp-surface-raised focus:outline-none focus:ring-2 focus:ring-wp-accent"
        onClick={() => {
          setOpen((value) => !value);
        }}
      >
        <User size={16} />
        <span className="text-sm max-lg:hidden">{userLabel(session?.user)}</span>
      </button>
      {open && (
        <div
          role="menu"
          className="absolute end-0 z-10 mt-1 flex w-64 flex-col gap-3 rounded-md border border-wp-border bg-wp-surface p-3 shadow-lg"
        >
          <label className="flex flex-col gap-1 text-sm">
            {t('userMenu.language')}
            <select
              className={select}
              value={cultures.find((c) => culture.startsWith(c)) ?? 'en'}
              onChange={(event) => {
                void setCulture(event.target.value);
                prefs.write('language', event.target.value);
              }}
            >
              {cultures.map((c) => (
                <option key={c} value={c}>
                  {t(`language.${c}`)}
                </option>
              ))}
            </select>
          </label>
          <label className="flex flex-col gap-1 text-sm">
            {t('userMenu.theme')}
            <select
              className={select}
              value={theme}
              onChange={(event) => {
                chooseTheme(event.target.value as ThemeName);
              }}
            >
              {themes.map((name) => (
                <option key={name} value={name}>
                  {t(`userMenu.themes.${name}`)}
                </option>
              ))}
            </select>
          </label>
          <label className="flex flex-col gap-1 text-sm">
            {t('userMenu.timeDisplay')}
            <select
              className={select}
              value={timeDisplay}
              onChange={(event) => {
                const next = event.target.value as TimeDisplay;
                setTimeDisplay(next);
                prefs.write('timeDisplay', next);
              }}
            >
              <option value="user">{t('userMenu.timeUser')}</option>
              <option value="site">{t('userMenu.timeSite')}</option>
            </select>
          </label>
          <p className="text-xs text-wp-text-muted">
            {t('userMenu.about', { product: site.data?.product ?? '', version: site.data?.version ?? '' })}
          </p>
          <button
            type="button"
            role="menuitem"
            className="rounded-md border border-wp-border px-3 py-1.5 text-sm hover:bg-wp-surface-raised"
            onClick={() => {
              void signOut();
            }}
          >
            {t('userMenu.signOut')}
          </button>
        </div>
      )}
    </div>
  );
}
