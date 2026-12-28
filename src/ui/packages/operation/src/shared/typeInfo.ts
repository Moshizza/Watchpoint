import type { AvailableCommand } from '../commands/model.ts';
import { attributesOf, type DeviceTypeInfo, type PropertyInfo } from '@watchpoint/expressions';

/** The members of a flattened type definition (`GET /types/{id}/versions/{version}`, MDL §4.1) the editor uses. */
export interface TypeDefinition {
  ref: { id: string; version: string };
  category: string;
  lineage: { id: string; version: string }[];
  capabilities: Record<string, unknown>;
  properties: Record<
    string,
    {
      valueType: string;
      enumValues?: { code: string }[];
      itemType?: string | null;
      unit?: string | null;
      history?: { mode: string };
    }
  >;
  events: Record<string, unknown>;
  commands?: Record<string, { parameters: AvailableCommand['parameters'] }>;
  /** The parameter schema of the attributes (SCM §4.4). */
  attributes?: unknown;
}

/** The checker's view of a type definition (EXP §8 `DeviceTypeInfo`). */
export function typeInfoOf(definition: TypeDefinition): DeviceTypeInfo {
  const properties: Record<string, PropertyInfo> = {};
  for (const [path, property] of Object.entries(definition.properties)) {
    properties[path] = {
      valueType: property.valueType,
      ...(property.enumValues === undefined ? {} : { enumValues: property.enumValues.map((value) => value.code) }),
      ...(property.itemType === undefined ? {} : { itemType: property.itemType }),
      ...(property.unit === undefined ? {} : { unit: property.unit }),
    };
  }
  return {
    id: definition.ref.id,
    capabilities: Object.keys(definition.capabilities),
    properties,
    attributes: attributesOf(definition.attributes),
    lineage: definition.lineage.map((ref) => ref.id),
  };
}
