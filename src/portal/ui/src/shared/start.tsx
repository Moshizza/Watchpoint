import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { initI18n } from '@watchpoint/i18n';
import { applyTheme } from '@watchpoint/ui';
import { type ReactNode, StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter } from 'react-router';
import { type Api, createApi, PortalError } from '../api.ts';
import { startLanguage } from './language.ts';
import { ApiContext } from './session.tsx';
import '@watchpoint/ui/skins.css';
import '../styles.css';

export function createQueries(api: Api): QueryClient {
  const queries = new QueryClient({
    defaultOptions: {
      queries: {
        // A refusal is an answer; only a portal that cannot be reached is asked again.
        retry: (count, error) => count < 2 && error instanceof PortalError && error.status === 0,
      },
    },
  });
  api.onSignedOut = () => void queries.refetchQueries({ queryKey: ['session'] });
  return queries;
}

/** Starts a page; `basename` is where its addresses begin. */
export async function start(basename: string, page: ReactNode): Promise<void> {
  const dark = window.matchMedia('(prefers-color-scheme: dark)');
  const theme = () => applyTheme(dark.matches ? 'dark' : 'light');
  theme();
  dark.addEventListener('change', theme);
  await initI18n({ culture: startLanguage() });
  const api = createApi();
  const root = document.getElementById('root');
  if (root !== null) {
    createRoot(root).render(
      <StrictMode>
        <QueryClientProvider client={createQueries(api)}>
          <ApiContext value={api}>
            <BrowserRouter basename={basename}>{page}</BrowserRouter>
          </ApiContext>
        </QueryClientProvider>
      </StrictMode>,
    );
  }
}
