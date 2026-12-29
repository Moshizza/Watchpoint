/** Name of this package (workspace smoke test UIC-U-003). */
export const packageName = '@watchpoint/api-client';

export * from './auth.ts';
export * from './client.ts';
export * from './errors.ts';
export * from './pages.ts';
import type { components } from './generated/schema.d.ts';

export type { components, operations, paths } from './generated/schema.d.ts';
/** What the API sends and takes, by its name in the document (API §5.7): new code uses these and writes no type of its own. */
export type Schemas = components['schemas'];
