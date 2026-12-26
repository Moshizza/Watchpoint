import shared from '../../ui/eslint.config.ts';

// The rules of the product's interface (spec UIC §3.1): texts from t(), logical directions, no direct fetch().
export default [
  { ignores: ['src/generated/', 'dist/'] },
  ...shared,
  // The only place that calls the portal.
  { files: ['src/api.ts'], rules: { 'wp/no-direct-fetch': 'off' } },
];
