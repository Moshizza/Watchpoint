import shared from '../../ui/eslint.config.ts';

// The rules of the product's interface (spec UIC §3.1): texts from t(), logical directions, no direct fetch().
export default [
  { ignores: ['src/generated/', 'dist/'] },
  ...shared,
  // The only place that calls the portal; the tests in a browser ask the mail server.
  { files: ['src/api.ts', 'browser/**'], rules: { 'wp/no-direct-fetch': 'off' } },
];
