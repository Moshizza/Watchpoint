import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { MoreFound } from '@watchpoint/operation';
import { useState } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { fieldClass } from './fields.tsx';
import { registryKeys, useRegistryApi } from './queries.ts';
import { linkDocument, linkKinds, registryTypes } from './registryTypes.ts';

/** A link of the device as the editor shows it: live, or created/deleted by the active draft. */
export interface ShownLink {
  id: string;
  kind: string;
  from: string;
  to: string;
  version: number | null;
  mark: 'create' | 'delete' | undefined;
}

/**
 * The links tab of a device (UIF §8): its links in both directions (outgoing "→", incoming "←"), with the active
 * draft's creations and deletions; add a link (kind + target device), remove one. Links are draft entries
 * (`registry.link`): editing needs an active draft.
 */
export function LinksEditor(props: { deviceId: string; readOnly: boolean }) {
  const t = useT('app');
  const registry = useRegistryApi();
  const { api, draft, update } = useDrafts();
  const queryClient = useQueryClient();
  const [kind, setKind] = useState<string>(linkKinds[0]);
  const [search, setSearch] = useState('');
  const [target, setTarget] = useState<string | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);

  const links = useQuery({
    queryKey: [...registryKeys.links(props.deviceId), draft?.id ?? null, draft?.version ?? null],
    queryFn: async (): Promise<ShownLink[]> => {
      const live = await registry.links(props.deviceId);
      const entries = draft?.entries.filter((entry) => entry.ref.type === registryTypes.link) ?? [];
      const shown: ShownLink[] = live.map((link) => {
        const doc = linkDocument(link);
        const entry = entries.find((candidate) => candidate.ref.id === link.id);
        return {
          id: link.id,
          kind: doc['kind'] as string,
          from: link.from,
          to: link.to,
          version: link.version,
          mark: entry?.operation === 'delete' ? 'delete' : undefined,
        };
      });
      for (const entry of entries.filter((candidate) => candidate.operation === 'create')) {
        if (draft === undefined) {
          break;
        }
        const object = await api.getObject(draft.id, entry.ref);
        const content = object.document?.content as { from?: string; to?: string; kind?: string } | undefined;
        if (content !== undefined && (content.from === props.deviceId || content.to === props.deviceId)) {
          shown.push({
            id: entry.ref.id,
            kind: content.kind ?? '',
            from: content.from ?? '',
            to: content.to ?? '',
            version: null,
            mark: 'create',
          });
        }
      }
      return shown;
    },
  });

  const names = useQuery({
    queryKey: ['registry', 'linkNames', props.deviceId, (links.data ?? []).map((link) => link.id)],
    enabled: links.data !== undefined,
    queryFn: async () => {
      const others = new Set((links.data ?? []).map((link) => (link.from === props.deviceId ? link.to : link.from)));
      const found = new Map<string, string>();
      await Promise.all(
        [...others].map(async (id) => {
          try {
            found.set(id, (await registry.device(id)).displayName);
          } catch {
            found.set(id, id);
          }
        }),
      );
      return found;
    },
  });

  const candidates = useQuery({
    queryKey: ['registry', 'linkTargets', search],
    enabled: search.trim().length >= 2,
    queryFn: () => registry.devices({ text: search }, { limit: 10 }),
  });

  const change = async (body: Parameters<typeof api.setEntry>[1]) => {
    if (draft === undefined) {
      return;
    }
    setError(undefined);
    try {
      update((await api.setEntry(draft, body)).draft);
      await queryClient.invalidateQueries({ queryKey: registryKeys.links(props.deviceId) });
    } catch (failure) {
      setError(failure);
    }
  };

  const add = () => {
    if (target === undefined) {
      return;
    }
    void change({
      ref: { type: registryTypes.link, id: crypto.randomUUID() },
      operation: 'create',
      baseVersion: null,
      content: { from: props.deviceId, to: target, kind },
    });
    setTarget(undefined);
    setSearch('');
  };

  const remove = (link: ShownLink) => {
    if (link.mark === 'create') {
      const entry = draft?.entries.find((candidate) => candidate.ref.id === link.id);
      if (draft !== undefined && entry !== undefined) {
        void api.removeEntry(draft, entry.entryId).then(update, setError);
      }
      return;
    }
    void change({ ref: { type: registryTypes.link, id: link.id }, operation: 'delete', baseVersion: link.version });
  };

  const editable = draft !== undefined && !props.readOnly;
  return (
    <section aria-label={t('config.registry.links.title')} data-testid="links-editor" className="flex flex-col gap-2">
      {error === undefined ? null : <PageError error={error} />}
      {links.error === null ? null : <PageError error={links.error} />}
      <ul className="flex flex-col gap-1 text-sm">
        {(links.data ?? []).map((link) => {
          const outgoing = link.from === props.deviceId;
          const other = outgoing ? link.to : link.from;
          const label = t(`config.registry.links.kinds.${link.kind}`);
          return (
            <li
              key={link.id}
              data-testid={`link-${link.id}`}
              data-draft-mark={link.mark}
              className="flex items-center gap-2"
            >
              <span>
                {outgoing
                  ? t('config.registry.links.outgoing', { kind: label })
                  : t('config.registry.links.incoming', { kind: label })}
              </span>
              {link.mark === 'delete' ? (
                <s>{names.data?.get(other) ?? other}</s>
              ) : (
                <span>{names.data?.get(other) ?? other}</span>
              )}
              {link.mark === undefined ? null : (
                <span className="text-wp-text-muted">{t(`config.drafts.mark.${link.mark}`)}</span>
              )}
              {editable && link.mark !== 'delete' ? (
                <button
                  type="button"
                  className={buttonClass}
                  onClick={() => {
                    remove(link);
                  }}
                >
                  {t('config.registry.links.remove')}
                </button>
              ) : null}
            </li>
          );
        })}
      </ul>
      {(links.data ?? []).length === 0 && links.isSuccess ? (
        <p className="text-sm text-wp-text-muted">{t('config.registry.links.none')}</p>
      ) : null}
      {editable ? (
        <div className="flex flex-wrap items-end gap-2 text-sm">
          <label className="flex flex-col gap-1">
            {t('config.registry.links.kind')}
            <select
              className={fieldClass}
              value={kind}
              onChange={(event) => {
                setKind(event.target.value);
              }}
            >
              {linkKinds.map((value) => (
                <option key={value} value={value}>
                  {t(`config.registry.links.kinds.${value}`)}
                </option>
              ))}
            </select>
          </label>
          <label className="flex flex-col gap-1">
            {t('config.registry.links.target')}
            <input
              type="search"
              className={fieldClass}
              value={search}
              onChange={(event) => {
                setSearch(event.target.value);
              }}
            />
          </label>
          <select
            aria-label={t('config.registry.links.targetChoice')}
            className={fieldClass}
            value={target ?? ''}
            onChange={(event) => {
              setTarget(event.target.value === '' ? undefined : event.target.value);
            }}
          >
            <option value="">{t('config.registry.links.pick')}</option>
            {(candidates.data?.items ?? [])
              .filter((device) => device.id !== props.deviceId)
              .map((device) => (
                <option key={device.id} value={device.id}>
                  {device.displayName}
                </option>
              ))}
          </select>
          <MoreFound more={candidates.data?.nextCursor != null} />
          <button type="button" className={buttonClass} disabled={target === undefined} onClick={add}>
            {t('config.registry.links.add')}
          </button>
        </div>
      ) : draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
    </section>
  );
}
