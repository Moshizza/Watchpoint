import type { PropertyInfo } from '@watchpoint/expressions';
import { describe, expect, it } from 'vitest';
import type { PlanElement } from './document.ts';
import {
  conditionKinds,
  conditionOf,
  draftOf,
  effects,
  hasRules,
  operatorsOf,
  ruleOf,
  type RuleDraft,
} from './rules.ts';

const properties = new Map<string, PropertyInfo>([
  ['door.position', { valueType: 'enum', enumValues: ['open', 'closed', 'forced'] }],
  ['temp.value', { valueType: 'decimal' }],
  ['lock.locked', { valueType: 'boolean' }],
  ['info.text', { valueType: 'string' }],
]);
const back = (when: object) => conditionOf(draftOf({ when }, properties).condition, properties);
const element = (type: string, more: object = {}) => ({ id: 'e', layer: 'l', type, ...more }) as PlanElement;

describe('the rules of an element', () => {
  it('SYN-U-081 reads a condition of every kind and writes the same one', () => {
    for (const when of [
      { state: ['alarm', 'fault'] },
      { property: 'door.position', in: ['open', 'forced'] },
      { property: 'temp.value', gt: 30 },
      { property: 'temp.value', lt: -2.5 },
      { property: 'temp.value', equals: 0 },
      { property: 'lock.locked', equals: false },
      { property: 'info.text', equals: '30' },
      { expression: 'device.temp.value > 3' },
    ]) {
      expect(back(when), JSON.stringify(when)).toEqual(when);
    }
    // One value of a list is a list of one: the viewer takes both for the same.
    expect(back({ property: 'door.position', equals: 'open' })).toEqual({ property: 'door.position', in: ['open'] });
    // A property the type does not have any more stays as it was written.
    expect(back({ property: 'gone.value', gt: 4 })).toEqual({ property: 'gone.value', gt: 4 });
  });

  it('SYN-U-330 a condition that is not complete is none, and a value has the type of its property', () => {
    const condition = draftOf(undefined, properties).condition;
    const none = [
      { ...condition, kind: 'state' as const, states: [] },
      { ...condition, kind: 'property' as const, property: 'temp.value', operator: 'gt' as const, values: ['hot'] },
      { ...condition, kind: 'property' as const, property: 'door.position', operator: 'in' as const, values: [] },
      { ...condition, kind: 'property' as const, property: '', operator: 'equals' as const, values: ['a'] },
      { ...condition, kind: 'expression' as const, expression: '  ' },
    ];
    expect(none.map((draft) => conditionOf(draft, properties))).toEqual([
      undefined,
      undefined,
      undefined,
      undefined,
      undefined,
    ]);
    expect(
      conditionOf(
        { ...condition, kind: 'property', property: 'temp.value', operator: 'gt', values: ['12,5'] },
        properties,
      ),
    ).toEqual({ property: 'temp.value', gt: 12.5 });
    expect(operatorsOf(properties.get('door.position'))).toEqual(['in']);
    expect(operatorsOf(properties.get('temp.value'))).toEqual(['gt', 'lt', 'equals']);
    expect(operatorsOf(properties.get('lock.locked'))).toEqual(['equals']);
  });

  it('SYN-U-080 a rule needs a condition and something it does, and keeps what the dialog does not show', () => {
    const rule = { when: { state: ['alarm'] }, fill: 'state', blink: true, icon: 'door-open', badge: 'hot', later: 1 };
    const draft = draftOf(rule, properties);
    expect(ruleOf(draft, properties)).toEqual(rule);
    const nothing: RuleDraft = { ...draft, does: {}, kept: {} };
    expect(ruleOf(nothing, properties)).toBeUndefined();
    expect(ruleOf({ ...draft, does: { visibility: false } }, properties)).toEqual({
      when: { state: ['alarm'] },
      visibility: false,
      later: 1,
    });
    // A usual value says nothing.
    expect(ruleOf({ ...nothing, does: { blink: false, badge: ' ' } }, properties)).toBeUndefined();
    expect(effects).toEqual(['fill', 'stroke', 'icon', 'blink', 'badge', 'visibility']);
  });

  it('SYN-U-331 offers rules only where the viewer follows them', () => {
    expect(
      ['device', 'zone', 'value', 'gauge', 'bar', 'sparkline'].map((type) => hasRules(element(type))),
    ).not.toContain(false);
    expect(['shape', 'text', 'group', 'widget'].map((type) => hasRules(element(type)))).not.toContain(true);
    expect(conditionKinds(element('device', { device: 'd' }))).toEqual(['state', 'property', 'expression']);
    // A zone has the worst state of what is in it, and no properties; a shape has nothing that could change.
    expect(conditionKinds(element('zone'))).toEqual(['state']);
    expect(conditionKinds(element('shape'))).toEqual([]);
  });
});
