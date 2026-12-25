import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useErrorText, usePermissions } from '@watchpoint/operation';
import type { ReactNode } from 'react';
import { ObjectUsers, usersInTheWay } from './ObjectUsers.tsx';
import { sectionOf } from './routes.ts';

/** A failure shown inside the page, translated through `errors.<code>`: a 403 never crashes the editor (UIF §4). */
export function PageError(props: { error: unknown }) {
  const errorText = useErrorText();
  const text = errorText(props.error);
  const forbidden = props.error instanceof ApiError && props.error.status === 403;
  return (
    <div role="alert" data-testid={forbidden ? 'config-forbidden' : 'config-error'} className="text-wp-state-alarm-fg">
      <p>{text.title}</p>
      {usersInTheWay(props.error).map((args, index) => (
        <ObjectUsers key={index} args={args} />
      ))}
      {text.traceId === undefined ? null : <p className="text-xs opacity-70">{text.traceId}</p>}
    </div>
  );
}

/**
 * Frame of a configuration page: its title, then the content, or the failure of the page's main request. Pages
 * under a navigator section whose permission the caller lacks show the forbidden message without calling the API.
 */
export function ConfigPage(props: {
  path: string;
  title: string;
  error?: unknown;
  /** The right to see the page's live data was lost while it was open (API §8.6): the page shows that instead. */
  accessEnded?: boolean;
  toolbar?: ReactNode;
  children?: ReactNode;
}) {
  const t = useT('app');
  const permissions = usePermissions();
  const section = sectionOf(props.path);
  const denied = permissions.ready && section !== undefined && !section.visible(permissions.has, permissions.codes);
  return (
    <section className="flex h-full flex-col gap-3 p-4" aria-label={props.title}>
      <header className="flex items-center gap-2">
        <h1 className="text-lg font-semibold" tabIndex={-1} data-page-title>
          {props.title}
        </h1>
        <div className="flex flex-1 justify-end gap-2">{props.toolbar}</div>
      </header>
      {denied ? (
        <p role="alert" data-testid="config-forbidden">
          {t('config.forbidden')}
        </p>
      ) : props.accessEnded === true ? (
        <p role="alert" data-testid="config-access-ended" className="text-wp-state-alarm-fg">
          {t('config.accessEnded')}
        </p>
      ) : props.error !== undefined && props.error !== null ? (
        <PageError error={props.error} />
      ) : (
        props.children
      )}
    </section>
  );
}
