/** User content with optional translations (spec K §8.2). */
export interface LocalizedName {
  readonly default: string;
  readonly translations: Readonly<Record<string, string>>;
}

export interface Named {
  readonly displayName?: LocalizedName | null;
  readonly name?: LocalizedName | null;
  readonly vendorName?: string | null;
  readonly nativeId?: string | null;
}

/** Text of a localized name for `culture` (`fr-CA` → `fr-CA`, then `fr`, then the default). */
export function localize(name: LocalizedName, culture: string): string {
  const exact = name.translations[culture];
  if (exact !== undefined && exact !== '') {
    return exact;
  }
  const language = culture.split('-')[0] ?? culture;
  const base = name.translations[language];
  return base !== undefined && base !== '' ? base : name.default;
}

/** Display name of an entity: its display name or name, else the vendor name, else the native id. */
export function displayName(entity: Named, culture: string): string {
  const name = entity.displayName ?? entity.name;
  if (name !== undefined && name !== null) {
    const text = localize(name, culture);
    if (text !== '') {
      return text;
    }
  }
  return entity.vendorName ?? entity.nativeId ?? '';
}

export interface LocationNode extends Named {
  readonly id: string;
  readonly parentId: string | null;
}

/** The locations of a tree by their id: made once, since the names of all of them are asked for one after the other. */
const trees = new WeakMap<readonly LocationNode[], ReadonlyMap<string, LocationNode>>();

/** Names of a location and its ancestors from the root to the location itself. */
export function locationPathNames(location: LocationNode, tree: readonly LocationNode[], culture: string): string[] {
  let byId = trees.get(tree);
  if (byId === undefined) {
    trees.set(tree, (byId = new Map(tree.map((node) => [node.id, node] as const))));
  }
  const names: string[] = [];
  const seen = new Set<string>();
  for (let node: LocationNode | undefined = location; node !== undefined && !seen.has(node.id);) {
    seen.add(node.id);
    names.unshift(displayName(node, culture));
    node = node.parentId === null ? undefined : byId.get(node.parentId);
  }
  return names;
}
