// @vitest-environment happy-dom
import { describe, expect, it } from 'vitest';
import { iconNames, iconPath, iconSource, isIcon } from './icons.ts';

describe('the icons of plans', () => {
  it('SYN-U-362 gives each icon it offers as a picture in the colour asked for, and nothing for another', () => {
    expect(new Set(iconNames).size).toBe(iconNames.length);
    for (const name of iconNames) {
      // As the format of plans takes them (schemas/synoptic.schema.json).
      expect(name).toMatch(/^[a-z0-9]+(-[a-z0-9]+)*$/);
      const source = iconSource(iconPath(name, '#ff0000')) ?? '';
      expect(source).toMatch(/^<svg [^>]*xmlns="http:\/\/www.w3.org\/2000\/svg"/);
      expect(source).toContain('stroke="#ff0000"');
      expect(source).toMatch(/<(path|circle|rect|line|polyline)/);
    }
    expect(isIcon('no-such-icon')).toBe(false);
    expect(isIcon('constructor')).toBe(false);
    expect(iconSource('icon:no-such-icon/#ff0000')).toBeUndefined();
    expect(iconSource('/api/v1/files/f/content')).toBeUndefined();
  });

  it('SYN-U-362 writes a colour as a colour, whatever a plan has there', () => {
    const source = iconSource(iconPath('flame', '"><script>alert(1)</script>')) ?? '';
    expect(source).not.toContain('<script');
  });
});
