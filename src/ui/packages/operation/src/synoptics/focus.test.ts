// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';

import { bestPlan, chainOf, isWorking, restMs } from './focus.ts';

const places = [
  { id: 'site', parentId: null },
  { id: 'building', parentId: 'site' },
  { id: 'floor', parentId: 'building' },
];

describe('show on plan', () => {
  it('SYN-U-045 takes the plan of the deepest place that holds the device, else one that shows it', () => {
    const chain = chainOf(places, 'floor');
    expect(chain.map((p) => p.id)).toEqual(['site', 'building', 'floor']);
    const plans = [{ id: 'a', location: 'site' }, { id: 'b', location: 'building' }, { id: 'c' }];
    expect(bestPlan(plans, chain)).toBe('b');
    expect(bestPlan([{ id: 'c' }, { id: 'd', location: 'elsewhere' }], chain)).toBe('c');
    expect(bestPlan([], chain)).toBeUndefined();
  });

  it('SYN-U-046 does not take a plan away from somebody working in it', () => {
    const root = document.createElement('div');
    expect(isWorking(root, 0, restMs)).toBe(false);
    expect(isWorking(root, 1, restMs)).toBe(true);
    root.innerHTML = '<div role="dialog"></div>';
    expect(isWorking(root, 0, restMs)).toBe(true);
  });
});
