import { initI18n } from '@watchpoint/i18n';
import { applyTheme, skinNames, themeNames } from '@watchpoint/ui';
import '@watchpoint/ui/skins.css';
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { Showcase } from './Showcase.tsx';
import './styles.css';
import { texts } from './texts.ts';

/** `?skin=ocean&theme=light&culture=ar&part=menu`; without them the standard skin, dark, English, all parts. */
const asked = new URLSearchParams(location.search);
const culture = asked.get('culture') === 'ar' ? 'ar' : 'en';
const skin = skinNames.find((name) => name === asked.get('skin')) ?? 'dawn';
const theme = themeNames.find((name) => name === asked.get('theme')) ?? 'dark';

applyTheme(theme, document.documentElement, skin);
document.documentElement.lang = culture;
document.documentElement.dir = culture === 'ar' ? 'rtl' : 'ltr';
await initI18n({ culture });
createRoot(document.getElementById('root') as HTMLElement).render(
  <StrictMode>
    <Showcase t={texts[culture]} part={asked.get('part') ?? 'all'} look={{ skin, theme, culture }} />
  </StrictMode>,
);
