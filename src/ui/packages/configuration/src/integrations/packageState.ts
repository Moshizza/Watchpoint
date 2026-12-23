import type { ConnectionRecord, PackageRecord } from './integrationsApi.ts';

/** The state shown for a version: the server's, or `superseded` when a newer version is active too (UIF §7.1). */
export type ShownPackageState = PackageRecord['state'] | 'superseded';

export type SignatureStatus =
  'watchpoint' | 'builtin' | 'development' | 'unsigned' | 'invalid' | 'untrusted' | 'unknown';

/** Compares two semantic versions (SemVer 2.0 §11), oldest first. */
export function compareVersions(a: string, b: string): number {
  const parse = (version: string) => {
    const [core = '', ...pre] = (version.split('+')[0] ?? '').split('-');
    return { core: core.split('.').map(Number), pre: pre.join('-') };
  };
  const x = parse(a);
  const y = parse(b);
  for (let i = 0; i < 3; i += 1) {
    const difference = (x.core[i] ?? 0) - (y.core[i] ?? 0);
    if (difference !== 0) {
      return difference;
    }
  }
  if (x.pre === y.pre) {
    return 0;
  }
  if (x.pre === '' || y.pre === '') {
    return x.pre === '' ? 1 : -1;
  }
  const left = x.pre.split('.');
  const right = y.pre.split('.');
  for (let i = 0; i < Math.max(left.length, right.length); i += 1) {
    const l = left[i];
    const r = right[i];
    if (l === undefined || r === undefined) {
      return l === undefined ? -1 : 1;
    }
    if (l !== r) {
      const numeric = [/^\d+$/.test(l), /^\d+$/.test(r)];
      return numeric[0] === true && numeric[1] === true
        ? Number(l) - Number(r)
        : numeric[0] === numeric[1]
          ? l < r
            ? -1
            : 1
          : numeric[0] === true
            ? -1
            : 1;
    }
  }
  return 0;
}

/** Several versions of a package may be active at once (IRT §4.5): the older active ones are superseded. */
export function shownState(record: PackageRecord, all: readonly PackageRecord[]): ShownPackageState {
  return record.state === 'active' &&
    all.some(
      (other) =>
        other.id === record.id && other.state === 'active' && compareVersions(other.version, record.version) > 0,
    )
    ? 'superseded'
    : record.state;
}

const invalidSignature = ['signature_invalid', 'hash_mismatch', 'file_unlisted'];

/** What is known of a package's signature (IRT §4.4), from its source, its key and its problems. */
export function signatureOf(record: PackageRecord): SignatureStatus {
  const codes = record.problems.map((problem) => problem.code.replace('irt.package.', ''));
  if (codes.includes('unsigned')) {
    return 'unsigned';
  }
  if (codes.some((code) => invalidSignature.includes(code))) {
    return 'invalid';
  }
  if (codes.includes('untrusted_key')) {
    return 'untrusted';
  }
  if (record.signedByDevelopmentKey) {
    return 'development';
  }
  // Verification stopped before (or at another problem than) the signature: nothing is claimed about it.
  if (record.state === 'found' || record.state === 'invalid' || record.state === 'removed') {
    return 'unknown';
  }
  return record.source === 'builtin' ? 'builtin' : 'watchpoint';
}

/** The connections that use a package version. */
export const connectionsOf = (record: PackageRecord, connections: readonly ConnectionRecord[]) =>
  connections.filter(
    (connection) => connection.packageId === record.id && connection.packageVersion === record.version,
  );

/** The documentation file of a culture: `README.fr.md`, else `README.md`, else the first one. */
export function docFor(docs: readonly string[], culture: string): string | undefined {
  const language = culture.split('-')[0] ?? culture;
  const named = (name: string) => docs.find((doc) => doc.toLowerCase() === name.toLowerCase());
  return named(`README.${language}.md`) ?? named('README.md') ?? docs.find((doc) => doc.endsWith('.md'));
}
