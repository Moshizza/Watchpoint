import type { ApiAnswer, ApiClient } from '@watchpoint/api-client';
import type { JSONSchema, JSONSchemaProperty } from '@watchpoint/ui';

/** A JSON Schema of an object type with the editor hints of SCM (`x-wp-ui.groups`, UIF §6). */
export interface ObjectSchema extends JSONSchema {
  properties: Record<string, JSONSchemaProperty & Record<string, unknown>>;
  'x-wp-ui'?: { groups?: { id: string; title: string }[] };
  [keyword: string]: unknown;
}

/** A live document as a module endpoint gives it. */
export interface LiveDocument {
  content: Record<string, unknown>;
  version: number;
}

/**
 * How the configuration UI reaches the objects of one configurable type (UIF §5.1): the module's read and quick-edit
 * endpoints (used without an active draft), the editor route and the schema of its forms. Editors (T3.11–T3.14) add
 * their types to the configuration extension.
 */
export interface ConfigObjectType {
  /** CFG type, e.g. `registry.location`. */
  type: string;
  /** Translation key (namespace `app`) of the type's name. */
  labelKey: string;
  /** Path of the object's editor, e.g. `/config/locations/{id}`. */
  route(id: string): string;
  /** Reads the live document through the module endpoint. */
  read(api: ApiClient, id: string): Promise<LiveDocument>;
  /** Quick edit through the module endpoint with `If-Match: version` (CFG §6.4): `200`, or `202 { draftId }`. */
  quickEdit?(api: ApiClient, id: string, content: Record<string, unknown>, version: number): Promise<ApiAnswer>;
  /** Schema of the editor's form and of the client-side validation. */
  schema?: ObjectSchema;
  /** Whether editors take a soft lock (CFG §9). */
  lockable?: boolean;
  /** There is always exactly this object (the site): its editor offers no deletion. */
  permanent?: boolean;
  /** Display label of a document (falls back to the id). */
  label?(content: Record<string, unknown> | undefined): string | undefined;
}
