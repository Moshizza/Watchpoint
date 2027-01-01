import js from '@eslint/js';
import { defineConfig, globalIgnores } from 'eslint/config';
import jsxA11y from 'eslint-plugin-jsx-a11y';
import reactHooks from 'eslint-plugin-react-hooks';
import wp from 'eslint-plugin-watchpoint';
import globals from 'globals';
import tseslint from 'typescript-eslint';
import rawControls from './raw-controls.json' with { type: 'json' };

// ESLint configuration of the UI workspace (spec UIC §3, §3.1).
export default defineConfig(
  globalIgnores([
    '**/node_modules/',
    '**/dist/',
    '**/out/',
    '**/coverage/',
    'packages/eslint-plugin-watchpoint/fixtures/',
    'packages/api-client/src/generated/',
    'packages/model/src/generated/',
  ]),
  js.configs.recommended,
  tseslint.configs.strict,
  reactHooks.configs.flat['recommended-latest'],
  jsxA11y.flatConfigs.strict,
  {
    languageOptions: {
      ecmaVersion: 2023,
      sourceType: 'module',
      globals: { ...globals.browser },
      parserOptions: { ecmaFeatures: { jsx: true } },
    },
    plugins: { wp },
    rules: {
      'wp/no-literal-strings': 'error',
      'wp/no-physical-direction-classes': 'error',
      'wp/no-direct-fetch': 'error',
    },
  },
  {
    // A page never tests `isError` before `data`; `keptQuery` decides what stays on screen (spec UIO §6.1).
    files: ['packages/operation/src/**/*.{ts,tsx}'],
    ignores: ['**/*.test.{ts,tsx}'],
    rules: {
      'no-restricted-syntax': [
        'error',
        {
          selector: 'MemberExpression[property.name=/^(isError|isRefetchError|isLoadingError)$/]',
          message: 'Use keptQuery (shared/keptQuery.ts) instead of testing isError before data (spec UIO §6.1).',
        },
        {
          selector: 'ObjectPattern > Property[key.name=/^(isError|isRefetchError|isLoadingError)$/]',
          message: 'Use keptQuery (shared/keptQuery.ts) instead of testing isError before data (spec UIO §6.1).',
        },
        {
          // `query.status === 'error'`, `status !== 'error'`, `switch (query.status) { case 'error': … }`.
          selector:
            ":matches(BinaryExpression[operator=/^[!=]==?$/]:matches([left.name='status'], [right.name='status'], [left.property.name='status'], [right.property.name='status']) > Literal[value='error'], SwitchStatement:matches([discriminant.name='status'], [discriminant.property.name='status']) > SwitchCase > Literal[value='error'])",
          message: "Use keptQuery (shared/keptQuery.ts) instead of testing status === 'error' (spec UIO §6.1).",
        },
      ],
    },
  },
  {
    // The web client is operation only (spec WEB §2); operationOnly.ts checks the finished bundle for the same.
    files: ['apps/web/**'],
    rules: {
      'no-restricted-imports': [
        'error',
        {
          patterns: [
            {
              group: [
                '@watchpoint/configuration',
                '@watchpoint/configuration/**',
                '**/packages/configuration/**',
                '@watchpoint/desktop',
                '@watchpoint/desktop/**',
                '@watchpoint/desktop-ui',
                '**/apps/desktop*/**',
                'monaco-editor',
                'monaco-editor/**',
              ],
              message: 'The web client contains operation only (spec WEB §2).',
            },
          ],
        },
      ],
    },
  },
  {
    // The controls of the product are the parts of @watchpoint/ui (spec UIC §9.2).
    files: ['**/*.tsx'],
    ignores: ['packages/ui/src/**', '**/*.test.tsx', '**/test-support/**', 'packages/testing/**'],
    rules: { 'wp/shared-parts': 'error' },
  },
  // Files that still have controls of their own, with how many: the list only shrinks and goes with issue #937.
  ...Object.entries(rawControls).map(([file, allowed]) => ({
    files: [file],
    rules: { 'wp/shared-parts': ['error', allowed] as ['error', number] },
  })),
  {
    // The REST client is the only place allowed to call fetch().
    files: ['packages/api-client/**'],
    rules: { 'wp/no-direct-fetch': 'off' },
  },
  {
    files: ['**/*.test.{ts,tsx}', 'tests/**'],
    rules: { 'wp/test-id-name': 'error' },
  },
  {
    // Tooling and configuration files run in Node.
    files: ['*.{ts,js}', 'tailwind/**', 'tests/**', 'packages/eslint-plugin-watchpoint/**'],
    languageOptions: { globals: { ...globals.node } },
  },
);
