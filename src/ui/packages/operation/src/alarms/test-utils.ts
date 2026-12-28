// Test helpers of the alarm screens (not exported by the package).
import type { WindowChannel } from '../platform.ts';
import type { AlarmItem } from './model.ts';

let counter = 0;

/** An alarm as the `alarms` topic delivers it once decoded. */
export function alarm(overrides: Partial<AlarmItem> = {}): AlarmItem {
  counter += 1;
  return {
    id: `a-${counter}`,
    ruleId: 'rule-1',
    ruleKey: 'door-forced',
    device: 'd1',
    state: 'active',
    priority: 150,
    band: 'high',
    titleKey: 'alarms.rules.doorForced.title',
    titleArgs: {},
    raisedAt: `2026-12-09T10:00:${String(counter % 60).padStart(2, '0')}.000Z`,
    lastOccurrenceAt: '2026-12-09T10:00:00.000Z',
    count: 1,
    conditionActive: true,
    acknowledgedAt: null,
    acknowledgedBy: null,
    ownerUser: null,
    ownerGroup: null,
    shelvedUntil: null,
    procedureId: null,
    escalationLevel: 0,
    acknowledgedByName: null,
    ownerUserName: null,
    ownerGroupName: null,
    mayAcknowledge: true,
    removed: false,
    ...overrides,
  };
}

/** An in-memory `BroadcastChannel`: every window's channel delivers to every other window's listeners. */
export function windowBus() {
  const all = new Set<(event: { data: unknown }) => void>();
  return (): WindowChannel => {
    const mine = new Set<(event: { data: unknown }) => void>();
    return {
      postMessage: (data) => {
        for (const listener of [...all]) {
          if (!mine.has(listener)) {
            listener({ data });
          }
        }
      },
      addEventListener: (_type, listener) => {
        all.add(listener);
        mine.add(listener);
      },
      removeEventListener: (_type, listener) => {
        all.delete(listener);
        mine.delete(listener);
      },
    };
  };
}
