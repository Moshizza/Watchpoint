import type { LocalizedName } from './names.ts';
import type { OverallState } from './states.ts';
import type { WpValue } from './wpvalue.ts';

// Friendly names for the API's entities. The OpenAPI document describes request bodies only, so the response shapes are
// written here after the registry contracts (Watchpoint.Registry/Contracts/Entities.cs); keep them in step.

export type Quality = 'good' | 'uncertain' | 'bad' | 'stale';
export type Connectivity = 'online' | 'degraded' | 'offline' | 'unknown';

export interface TypeRef {
  readonly id: string;
  readonly version: string;
}

export interface Location {
  readonly id: string;
  readonly parentId: string | null;
  readonly name: LocalizedName;
  readonly kind: 'site' | 'building' | 'floor' | 'zone' | 'room' | 'outdoor';
  readonly path: string;
  readonly depth: number;
  readonly tz: string | null;
  readonly address: string | null;
  readonly notes: string | null;
  readonly sortOrder: number;
  readonly version: number;
}

export interface Tag {
  readonly id: string;
  readonly familyId: string;
  readonly key: string;
  readonly name: LocalizedName;
  readonly color: string | null;
  readonly version: number;
}

export interface Server {
  readonly id: string;
  readonly type: TypeRef;
  readonly connectionId: string;
  readonly parentId: string | null;
  readonly nativeId: string;
  readonly displayName: LocalizedName | null;
  readonly vendorName: string;
  readonly locationId: string;
  readonly tags: readonly string[];
  readonly customFields: Readonly<Record<string, WpValue>>;
  readonly enabled: boolean;
  readonly maintenance: boolean;
  readonly version: number;
}

export interface Device {
  readonly id: string;
  readonly type: TypeRef;
  readonly serverId: string;
  readonly parentId: string | null;
  readonly nativeId: string;
  readonly displayName: LocalizedName | null;
  readonly vendorName: string;
  readonly locationId: string;
  readonly tags: readonly string[];
  readonly attributes: Readonly<Record<string, WpValue>>;
  readonly customFields: Readonly<Record<string, WpValue>>;
  readonly enabled: boolean;
  readonly maintenance: boolean;
  readonly orphaned: boolean;
  readonly createdAt: string;
  readonly version: number;
}

/** State of one property: its value (the JSON form) and quality. */
export interface PropertyState {
  readonly value: WpValue | null;
  readonly quality: Quality;
  readonly sourceTime: string | null;
  readonly receivedTime: string | null;
  readonly lastSeen: string | null;
  readonly sequence: number;
}

export interface HealthState {
  readonly connectivity: Connectivity;
  readonly faults: readonly string[];
  readonly reason: string | null;
  readonly lastContact: string | null;
  readonly since: string | null;
}

export interface DeviceState {
  readonly id: string;
  readonly displayName: string | null;
  readonly kind: string;
  readonly typeId: string;
  readonly typeVersion: string;
  readonly overall: OverallState;
  readonly underlying: OverallState;
  readonly cause: string | null;
  readonly serverUnavailable: boolean;
  readonly health: HealthState;
  readonly properties: Readonly<Record<string, PropertyState>>;
  readonly sequence: number;
  readonly updatedAt: string;
}
