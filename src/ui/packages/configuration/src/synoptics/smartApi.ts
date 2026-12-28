import { queryOptions, useQueries, useQuery, type UseQueryResult } from '@tanstack/react-query';
import { useCulture } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { pick, str } from '@watchpoint/operation/synoptics';
import { useMemo } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useRegistryApi } from '../registry/queries.ts';
import type { RegistryApi } from '../registry/registryApi.ts';
import type { PlanDocument } from './document.ts';
import { readSymbol, useSymbols } from './planApi.ts';
import { smartType } from './planStore.ts';
import { symbolsOf, type Known, type SmartSymbol } from './smartSymbols.ts';

/** A smart symbol to choose: one that the plan itself holds, or one of the site. */
export interface Listed {
  readonly id: string;
  readonly name: string;
  readonly of: 'plan' | 'site';
  /** How many published plans use one of the site. */
  readonly plans: number;
}

const definitions = (results: UseQueryResult<SmartSymbol>[]) => results.flatMap(({ data }) => data ?? []);

/** Reads one symbol of the site: that of the draft when it has one, else the published one. */
function useDefinition() {
  const { api: client } = useOperation();
  const { api, draft } = useDrafts();
  return (id: string) => {
    const entry = draft?.entries.find((e) => e.ref.type === smartType && e.ref.id === id);
    return queryOptions({
      queryKey: ['config', 'synoptics', 'smart', id, entry === undefined ? null : [draft?.id, entry.updatedAt]],
      enabled: entry?.operation !== 'delete',
      retry: false,
      queryFn: async () =>
        (entry === undefined || draft === undefined
          ? (await readSymbol(client, id)).content
          : (await api.getEntry(draft.id, entry.entryId)).content) as unknown as SmartSymbol,
    });
  };
}

/** The smart symbols there are for a plan, and the plan with those of the site that it uses, to be drawn. */
export function useSmartSymbols(document: PlanDocument) {
  const { culture } = useCulture();
  const { draft } = useDrafts();
  const library = useSymbols();
  const definition = useDefinition();
  const own = symbolsOf(document);
  const entries = (draft?.entries ?? []).filter((e) => e.ref.type === smartType);
  const drafted = entries.filter((e) => e.operation !== 'delete').map((e) => e.ref.id);
  const used = document.elements.flatMap((e) => (e.type === 'smartSymbolInstance' ? (str(e.definition) ?? []) : []));
  const wanted = [...new Set([...drafted, ...used.filter((id) => own.every((symbol) => symbol.id !== id))])];
  const read = useQueries({ queries: wanted.map(definition), combine: definitions });
  const shown = useMemo(
    () => (read.length === 0 ? document : ({ ...document, librarySymbols: read } as PlanDocument)),
    [document, read],
  );
  const deleted = new Set(entries.filter((e) => e.operation === 'delete').map((e) => e.ref.id));
  const published = (library.data?.smart ?? []).filter(({ id }) => !deleted.has(id));
  const listed: readonly Listed[] = [
    ...own.map(({ id, name }): Listed => ({ id, name: pick(name, culture), of: 'plan', plans: 0 })),
    ...published.map(({ id, name, plans }): Listed => {
      const changed = drafted.includes(id) ? read.find((one) => one.id === id) : undefined;
      return { id, name: changed === undefined ? name : pick(changed.name, culture), of: 'site', plans };
    }),
    ...read
      .filter(({ id }) => drafted.includes(id) && published.every((one) => one.id !== id))
      .map(({ id, name }): Listed => ({ id, name: pick(name, culture), of: 'site', plans: 0 })),
  ];
  return {
    shown,
    listed,
    /** Whether the person may change the symbols of the site. */
    changesSite: library.data?.changesSmart === true,
    error: library.error ?? undefined,
    /** Of what the plan uses. */
    definitionOf: (id: string | undefined) =>
      own.find((symbol) => symbol.id === id) ?? read.find((symbol) => symbol.id === id),
  };
}

/** One of the listed symbols as a whole. */
export function useSymbolOf(document: PlanDocument, id: string | undefined) {
  const definition = useDefinition();
  const own = symbolsOf(document).find((symbol) => symbol.id === id);
  const options = definition(id ?? '');
  const read = useQuery({
    ...options,
    enabled: id !== undefined && own === undefined && options.enabled !== false,
  });
  return { symbol: own ?? (id === undefined ? undefined : read.data), error: read.error ?? undefined };
}

/** What is looked at of what is linked to a device: nobody has a drawing for more. */
const mostLinked = 50;

/** A device, and what stands under it, above it, or is linked to it, that the person may see. */
async function linkedWith(registry: RegistryApi, id: string): Promise<{ own: Known; linked: readonly Known[] }> {
  const [own, children, links] = await Promise.all([registry.device(id), registry.children(id), registry.links(id)]);
  const known = new Set(children.items.map((child) => child.id));
  const others = [
    ...(own.parentId === null ? [] : [own.parentId]),
    ...links.items.flatMap(({ from, to }) => [from, to]),
  ]
    .filter((other) => other !== id && !known.has(other))
    .slice(0, mostLinked);
  const found = await Promise.all([...new Set(others)].map((other) => registry.device(other).catch(() => undefined)));
  const of = (device: { id: string; type: { id: string } }): Known => ({ id: device.id, type: device.type.id });
  return { own: of(own), linked: [...children.items, ...found.flatMap((one) => one ?? [])].map(of) };
}

export function useLinked(device: string | undefined) {
  const registry = useRegistryApi();
  return useQuery({
    queryKey: ['config', 'synoptics', 'linked', device],
    enabled: device !== undefined,
    retry: false,
    queryFn: () => linkedWith(registry, device ?? ''),
  });
}
