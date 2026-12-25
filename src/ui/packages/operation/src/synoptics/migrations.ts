/**
 * Brings a document to the current schema version, step by step, as `DocumentMigrator` does on the server (spec SYN §6).
 * Step `i` turns version `i + 1` into `i + 2`. The given document is never changed.
 */
export type MigrationStep = (document: Record<string, unknown>) => void;

export const steps: readonly MigrationStep[] = [];

export function migrate(
  document: Record<string, unknown>,
  migrations: readonly MigrationStep[] = steps,
): Record<string, unknown> | undefined {
  const version = document['schemaVersion'];
  const current = migrations.length + 1;
  if (typeof version !== 'number' || !Number.isInteger(version) || version < 1) {
    return document;
  }
  if (version > current) {
    return undefined;
  }
  if (version === current) {
    return document;
  }
  const copy = structuredClone(document);
  for (let i = version - 1; i < migrations.length; i += 1) {
    migrations[i]?.(copy);
    copy['schemaVersion'] = i + 2;
  }
  return copy;
}
