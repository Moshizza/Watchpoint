// @vitest-environment happy-dom
import { render, waitFor } from '@testing-library/react';
import type { ApiClient } from '@watchpoint/api-client';
import { useLayoutEffect } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { iconNames, iconPath, iconSource, isIcon, signPath } from './icons.ts';
import { createPictures } from './pictures.ts';

afterEach(() => {
  vi.unstubAllGlobals();
});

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

  it('SYN-U-366 puts a sign on a disc, which lies under it and has a colour or none that is written', () => {
    const source = iconSource(signPath('triangle-alert', '#ff0000', '#ffffff')) ?? '';
    expect(source).toContain('stroke="#ff0000"');
    expect(source).toMatch(/^<svg [^>]*viewBox="-2 -2 28 28"[^>]*><circle [^>]*fill="#ffffff"[^>]*><\/circle><path/);
    expect(iconSource(signPath('ban', '#ff0000', '"><script>'))).not.toContain('<script');
  });

  it('SYN-U-369 fills the sign of an alarm with its colour, and no other', () => {
    const alarm = iconSource(signPath('circle-alert', '#ff0000', '#ffffff', true)) ?? '';
    // The disc of the surface round it, the circle full of the colour, and what is in it in the colour of the surface.
    expect(alarm).toContain('stroke="#ffffff"');
    const [disc, circle] = alarm.match(/<circle [^>]*>/g) ?? [];
    expect(disc).toMatch(/r="14" fill="#ffffff"/);
    expect(circle).toMatch(/r="10".* fill="#ff0000" stroke="#ff0000"/);
    expect(iconSource(signPath('info', '#ff0000', '#ffffff'))).not.toContain('fill="#ff0000"');
  });

  it('SYN-U-362 is a picture also when the plan asks for it while the page is being drawn', async () => {
    const shown: string[] = [];
    vi.stubGlobal(
      'Image',
      class {
        src = '';
        decode() {
          shown.push(decodeURIComponent(this.src));
          return Promise.resolve();
        }
      },
    );
    const download = vi.fn();
    const pictures = createPictures({ download } as unknown as ApiClient);
    function Plan() {
      useLayoutEffect(() => {
        void pictures.hold(iconPath('flame', '#ff0000'), true).image;
      }, []);
      return null;
    }
    render(<Plan />);
    await waitFor(() => expect(shown).toHaveLength(1));
    expect(shown[0]).toMatch(/^data:image\/svg\+xml;charset=utf-8,<svg .*<path/);
    expect(download).not.toHaveBeenCalled();
  });
});
