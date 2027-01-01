import { useCulture, useT } from '@watchpoint/i18n';
import { applyTheme, Button, Field, Popover, Select, type ThemeName } from '@watchpoint/ui';
import { LogOut, User } from 'lucide-react';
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
  const name = userLabel(session?.user);
  const prefs = usePreferences();
  const site = useSiteInfo();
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

  return (
    <Popover
      label={t('userMenu.label')}
      align="end"
      trigger={
        <Button
          variant="quiet"
          size="sm"
          className="text-wp-text"
          aria-label={name === '' ? t('userMenu.label') : t('userMenu.labelOf', { name })}
          data-testid="user-menu"
        >
          <User aria-hidden="true" />
          <span className="max-w-32 truncate max-lg:hidden">{name}</span>
        </Button>
      }
    >
      <div className="flex w-64 flex-col gap-4">
        <Field label={t('userMenu.language')}>
          <Select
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
          </Select>
        </Field>
        <Field label={t('userMenu.theme')}>
          <Select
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
          </Select>
        </Field>
        <Field label={t('userMenu.timeDisplay')}>
          <Select
            value={timeDisplay}
            onChange={(event) => {
              const next = event.target.value as TimeDisplay;
              setTimeDisplay(next);
              prefs.write('timeDisplay', next);
            }}
          >
            <option value="user">{t('userMenu.timeUser')}</option>
            <option value="site">{t('userMenu.timeSite')}</option>
          </Select>
        </Field>
        <p className="text-xs text-wp-text-muted">
          {t('userMenu.about', { product: site.data?.product ?? '', version: site.data?.version ?? '' })}
        </p>
        <Button
          icon={<LogOut aria-hidden="true" className="rtl:-scale-x-100" />}
          onClick={() => {
            void signOut();
          }}
        >
          {t('userMenu.signOut')}
        </Button>
      </div>
    </Popover>
  );
}
