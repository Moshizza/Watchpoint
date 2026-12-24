import { ESLint } from 'eslint';
import { join } from 'node:path';
import { beforeAll, expect, it } from 'vitest';
import { workspaceRoot } from './workspace-paths.ts';

const fixtures = join(workspaceRoot, 'packages', 'eslint-plugin-watchpoint', 'fixtures');
let results: Map<string, string[]>;

beforeAll(async () => {
  // The real workspace configuration; ignore: false because the fixtures are excluded from the normal run.
  const eslint = new ESLint({ cwd: workspaceRoot, ignore: false });
  const lint = await eslint.lintFiles([join(fixtures, '*.{ts,tsx}')]);
  results = new Map(
    lint.map((result) => [
      result.filePath.slice(fixtures.length + 1),
      result.messages.map((message) => message.ruleId ?? `fatal: ${message.message}`),
    ]),
  );
});

it.each([
  ['literal-strings.tsx', 'wp/no-literal-strings'],
  ['physical-classes.tsx', 'wp/no-physical-direction-classes'],
  ['direct-fetch.ts', 'wp/no-direct-fetch'],
  ['test-names.test.ts', 'wp/test-id-name'],
])('UIC-U-002 fixture %s triggers %s', (file, rule) => {
  expect(results.get(file)).toContain(rule);
});

it('UIC-U-002 a fixture following the conventions has no problems', () => {
  expect(results.get('clean.tsx')).toEqual([]);
});

it.each([
  ["export const failed = (q: { status: string }) => q.status === 'error';", 1],
  ["export const fine = (q: { status: string }) => q.status !== 'error';", 1],
  ["export const failed = ({ status }: { status: string }) => 'error' === status;", 1],
  [
    "export const failed = (q: { status: string }) => { switch (q.status) { case 'error': return 1; default: return 0; } };",
    1,
  ],
  ['export const failed = (q: { isLoadingError: boolean }) => q.isLoadingError;', 1],
  ["export const failed = (job: { status: string }) => job.status === 'failed';", 0],
  ["export const failed = (event: { severity: string }) => event.severity === 'error';", 0],
])('UIO-U-116 the operation package does not test the state of a failed query: %s', async (code, expected) => {
  const eslint = new ESLint({ cwd: workspaceRoot });
  // An existing file, for the rules that need its TypeScript project.
  const filePath = join(workspaceRoot, 'packages', 'operation', 'src', 'shared', 'keptQuery.ts');
  const [result] = await eslint.lintText(code, { filePath });
  expect(result?.messages.filter((message) => message.fatal)).toEqual([]);
  expect(result?.messages.filter((message) => message.ruleId === 'no-restricted-syntax')).toHaveLength(expected);
});
