import { cleanup } from '@testing-library/react';
import { afterEach } from 'vitest';

afterEach(() => {
  cleanup();
  document.documentElement.dir = 'ltr';
  document.documentElement.lang = 'en';
});
