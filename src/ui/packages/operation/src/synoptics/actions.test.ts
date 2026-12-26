import { describe, expect, it } from 'vitest';

import { actionOf } from './actions.ts';

describe('what a click does', () => {
  it('SYN-U-040 opens the card of a device, or its page when the element says so', () => {
    expect(actionOf({ type: 'device', device: 'd' }, 'en')).toEqual({ kind: 'device', device: 'd', open: 'panel' });
    expect(actionOf({ type: 'device', device: 'd', onClick: 'page' }, 'en')).toMatchObject({ open: 'page' });
    expect(actionOf({ type: 'device', device: 'd', onClick: 'video' }, 'en')).toMatchObject({ open: 'panel' });
    expect(actionOf({ type: 'shape' }, 'en')).toBeUndefined();
  });

  it('SYN-U-042 leads from a zone or link to a plan or place, and nowhere for a target it does not open', () => {
    expect(actionOf({ type: 'zone', location: 'l' }, 'en')).toEqual({ kind: 'place', location: 'l' });
    expect(actionOf({ type: 'link', target: { synoptic: 'p' } }, 'en')).toEqual({ kind: 'plan', plan: 'p' });
    expect(actionOf({ type: 'link', target: { url: 'https://example.org' } }, 'en')).toEqual({
      kind: 'web',
      url: 'https://example.org',
    });
    expect(actionOf({ type: 'zone', devices: ['d'] }, 'en')).toBeUndefined();
  });

  it('SYN-U-041 carries the command of a button, and nothing for one without a device', () => {
    expect(
      actionOf({ type: 'commandButton', device: 'd', command: 'lockable.unlock', confirm: { en: 'Sure?' } }, 'en'),
    ).toEqual({ kind: 'command', device: 'd', command: 'lockable.unlock', arguments: {}, confirm: 'Sure?' });
    expect(actionOf({ type: 'commandButton', command: 'lockable.unlock' }, 'en')).toBeUndefined();
  });
});
