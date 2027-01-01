import { initI18n } from '@watchpoint/i18n';
import { applyTheme, standardSkin } from '@watchpoint/ui';
import { StrictMode, type ComponentType } from 'react';
import { createRoot } from 'react-dom/client';
import type { ShellPagesApi } from '../shared/shell.ts';
import type { PageProps } from './Pages.tsx';
import { textsFor } from './texts.ts';
import '@watchpoint/ui/skins.css';
import './style.css';

/** Mounts a local page with the API exposed by the preload and the texts of the OS language. */
export async function mount(Page: ComponentType<PageProps>): Promise<void> {
  const api = (window as unknown as { watchpointShell: ShellPagesApi }).watchpointShell;
  const { lang, dir, t } = textsFor(navigator.language);
  // The words of the shared parts themselves (show the password, close).
  await initI18n({ culture: lang });
  // No site is open here, so none has chosen a look: the standard one, dark as everywhere before somebody signs in.
  applyTheme('dark', document.documentElement, standardSkin);
  document.documentElement.lang = lang;
  document.documentElement.dir = dir;
  document.title = t('appName');
  const root = document.getElementById('root');
  if (root !== null) {
    createRoot(root).render(
      <StrictMode>
        <Page api={api} t={t} />
      </StrictMode>,
    );
  }
}
