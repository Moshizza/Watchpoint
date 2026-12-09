import { StrictMode, type ComponentType } from 'react';
import { createRoot } from 'react-dom/client';
import type { ShellPagesApi } from '../shared/shell.ts';
import type { PageProps } from './Pages.tsx';
import { textsFor } from './texts.ts';
import './style.css';

/** Mounts a local page with the API exposed by the preload and the texts of the OS language. */
export function mount(Page: ComponentType<PageProps>): void {
  const api = (window as unknown as { watchpointShell: ShellPagesApi }).watchpointShell;
  const { lang, dir, t } = textsFor(navigator.language);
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
